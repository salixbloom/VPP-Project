using Contracts.V1;
using Vpp.Eligibility;
using Vpp.Fleet;
using Vpp.Rules;

namespace Vpp.Ingest;

internal sealed record HomeMapRow(uint HomeId, uint CircuitId, float? NetLoadKw, bool Measured,
    bool Eligible, bool UnderDispatch, bool CircuitConstrained, float? LiveKw = null, float? MapX = null, float? MapY = null);

internal sealed record HomeMapResponse(long SimTimeSeconds, IReadOnlyList<HomeMapRow> Homes);

internal sealed record HomeDeviceDetail(uint DeviceId, string Kind, bool Enrolled, float MaxChargeKw,
    float MaxDischargeKw, double CapacityKwh, DeviceSnapshot? Reading, string[] EligibilityReasons);

internal sealed record HomeDetailResponse(long SimTimeSeconds, uint TransformerId, uint SubstationId,
    HomeMapRow Home, long? MeterEndSeconds, IReadOnlyList<HomeDeviceDetail> Devices);

/// <summary>One device kind's reported power now. Draw and supply are both non-negative and never netted.</summary>
internal sealed record PowerMixRow(string Kind, double DrawKw, double SupplyKw, int Devices, int Reporting,
    double VppSupplyKw = 0, int UnderDispatch = 0, int Enrolled = 0, double VppDrawKw = 0, int Held = 0);

internal sealed record PowerMixResponse(long SimTimeSeconds, IReadOnlyList<PowerMixRow> Kinds,
    double EnrolledStoredKwh, double EnrolledCapacityKwh, IReadOnlyList<uint> ConstrainedCircuits);

internal static class HomeMapProjection
{
    /// <summary>A battery the VPP keeps below this is being held full for a call, not used.</summary>
    private const float IdleKw = 0.05f;

    /// <summary>
    /// What a circuit, or the whole city, is using at this moment by device kind. Unlike
    /// <see cref="HomeMapRow.NetLoadKw"/> this never uses the meter, whose intervals are five
    /// minutes old at worst and cannot be split by device.
    /// </summary>
    internal static PowerMixResponse Mix(DeviceRegistry registry, FleetState fleet,
        CircuitConstraintTracker constraints, long now, uint? circuitId = null)
    {
        RegistrySnapshot roster = registry.Snapshot();
        IEnumerable<DeviceInfo> devices = circuitId.HasValue
            ? roster.HomesByCircuit[circuitId.Value].SelectMany(home => roster.DevicesByHome[home.HomeId])
            : roster.Devices.Values;
        SortedDictionary<DeviceKind, PowerMixRow> kinds = [];
        double stored = 0;
        double capacity = 0;
        foreach (DeviceInfo device in devices)
        {
            PowerMixRow row = kinds.TryGetValue(device.Kind, out PowerMixRow? existing)
                ? existing : new PowerMixRow(device.Kind.ToString(), 0, 0, 0, 0);
            DeviceSnapshot? reading = LiveReading(fleet, device.DeviceId, now);
            float? kw = reading?.LastPowerKw;
            float drawKw = Math.Max(0, kw ?? 0);
            float supplyKw = Math.Max(0, -(kw ?? 0));
            bool dispatched = reading?.UnderDispatch ?? false;
            bool idle = Math.Abs(kw ?? 0) < IdleKw;
            if (reading is not null && device is { Kind: DeviceKind.Battery, Enrolled: true })
            {
                stored += reading.LastStateOfChargeFraction * device.CapacityKwh;
                capacity += device.CapacityKwh;
            }

            kinds[device.Kind] = row with
            {
                DrawKw = row.DrawKw + drawKw,
                SupplyKw = row.SupplyKw + supplyKw,
                Devices = row.Devices + 1,
                Reporting = row.Reporting + (kw.HasValue ? 1 : 0),
                VppSupplyKw = row.VppSupplyKw + (dispatched ? supplyKw : 0),
                VppDrawKw = row.VppDrawKw + (dispatched ? drawKw : 0),
                UnderDispatch = row.UnderDispatch + (dispatched && !idle ? 1 : 0),
                Held = row.Held + (dispatched && idle ? 1 : 0),
                Enrolled = row.Enrolled + (device.Enrolled ? 1 : 0),
            };
        }

        IEnumerable<uint> circuits = circuitId.HasValue ? [circuitId.Value] : roster.HomesByCircuit.Select(circuit => circuit.Key).Order();
        return new PowerMixResponse(now, [.. kinds.Values], stored, capacity, [.. circuits.Where(constraints.IsConstrained)]);
    }

    private static DeviceSnapshot? LiveReading(FleetState fleet, uint deviceId, long now) =>
        fleet.Snapshot(deviceId, now) is { Confidence: > 0 } reading && !reading.IsFromAnotherRun(now) ? reading : null;

    internal static HomeMapResponse Build(DeviceRegistry registry, FleetState fleet, HomeMapState meters,
        CircuitConstraintTracker constraints, RulesProfile profile, long now, uint? circuitId = null)
    {
        RegistrySnapshot roster = registry.Snapshot();
        IEnumerable<HomeInfo> selected = circuitId.HasValue ? roster.HomesByCircuit[circuitId.Value] : roster.Homes.Values;
        List<HomeMapRow> homes = [];
        foreach (HomeInfo home in selected.OrderBy(home => home.CircuitId).ThenBy(home => home.HomeId))
        {
            homes.Add(Summarize(home, roster.DevicesByHome[home.HomeId], fleet, meters, constraints, profile, now));
        }

        return new HomeMapResponse(now, homes);
    }

    internal static HomeDetailResponse? Describe(uint homeId, DeviceRegistry registry, FleetState fleet,
        HomeMapState meters, CircuitConstraintTracker constraints, RulesProfile profile, long now)
    {
        RegistrySnapshot roster = registry.Snapshot();
        if (!roster.Homes.TryGetValue(homeId, out HomeInfo? home))
        {
            return null;
        }

        IEnumerable<DeviceInfo> devices = roster.DevicesByHome[homeId];
        List<HomeDeviceDetail> details = [];
        foreach (DeviceInfo device in devices.OrderBy(device => device.DeviceId))
        {
            DeviceSnapshot? reading = fleet.Snapshot(device.DeviceId, now);
            if (reading?.IsFromAnotherRun(now) == true)
            {
                reading = null;
            }

            FacilitySnapshot? facility = FacilitySnapshotBuilder.Build(device, reading);
            string[] reasons = facility.HasValue
                ? [.. FacilityEligibility.Evaluate(facility.Value, profile).Reasons.Select(reason => reason.ToString())]
                : [];
            details.Add(new HomeDeviceDetail(device.DeviceId, device.Kind.ToString(), device.Enrolled,
                device.MaxChargeKw, device.MaxDischargeKw, device.CapacityKwh, reading, reasons));
        }

        return new HomeDetailResponse(now, home.TransformerId, home.SubstationId,
            Summarize(home, devices, fleet, meters, constraints, profile, now), meters.Latest(homeId, now)?.EndSeconds, details);
    }

    private static HomeMapRow Summarize(HomeInfo home, IEnumerable<DeviceInfo> devices, FleetState fleet,
        HomeMapState meters, CircuitConstraintTracker constraints, RulesProfile profile, long now)
    {
        float kw = 0;
        bool reporting = false;
        bool eligible = false;
        bool dispatched = false;
        foreach (DeviceInfo device in devices)
        {
            if (LiveReading(fleet, device.DeviceId, now) is not { } reading)
            {
                continue;
            }

            kw += reading.LastPowerKw;
            reporting = true;
            dispatched |= reading.UnderDispatch && Math.Abs(reading.LastPowerKw) >= IdleKw;
            if (profile.WholesaleMarketAccess && !eligible)
            {
                FacilitySnapshot? facility = FacilitySnapshotBuilder.Build(device, reading);
                eligible = facility.HasValue && FacilityEligibility.Evaluate(facility.Value, profile).IsEligible;
            }
        }

        HomeMapState.MeterReading? meter = meters.Latest(home.HomeId, now);
        return new HomeMapRow(home.HomeId, home.CircuitId, meter?.NetKw ?? (reporting ? kw : null),
            meter.HasValue, eligible, dispatched, constraints.IsConstrained(home.CircuitId),
            reporting ? kw : null, home.HasMapX ? home.MapX : null, home.HasMapY ? home.MapY : null);
    }
}
