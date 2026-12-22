using Contracts.V1;
using Vpp.Eligibility;
using Vpp.Fleet;
using Vpp.Rules;

namespace Vpp.Ingest;

internal sealed record HomeMapRow(uint HomeId, uint CircuitId, float? NetLoadKw, bool Measured,
    bool Eligible, bool UnderDispatch, bool CircuitConstrained);

internal sealed record HomeMapResponse(long SimTimeSeconds, IReadOnlyList<HomeMapRow> Homes);

internal sealed record HomeDeviceDetail(uint DeviceId, string Kind, bool Enrolled, float MaxChargeKw,
    float MaxDischargeKw, double CapacityKwh, DeviceSnapshot? Reading, string[] EligibilityReasons);

internal sealed record HomeDetailResponse(long SimTimeSeconds, uint TransformerId, uint SubstationId,
    HomeMapRow Home, long? MeterEndSeconds, IReadOnlyList<HomeDeviceDetail> Devices);

internal static class HomeMapProjection
{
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
            if (reading?.LastSimTimeSeconds > now)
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
            if (fleet.Snapshot(device.DeviceId, now) is not { Confidence: > 0 } reading || reading.LastSimTimeSeconds > now)
            {
                continue;
            }

            kw += reading.LastPowerKw;
            reporting = true;
            dispatched |= reading.UnderDispatch;
            if (profile.WholesaleMarketAccess && !eligible)
            {
                FacilitySnapshot? facility = FacilitySnapshotBuilder.Build(device, reading);
                eligible = facility.HasValue && FacilityEligibility.Evaluate(facility.Value, profile).IsEligible;
            }
        }

        HomeMapState.MeterReading? meter = meters.Latest(home.HomeId, now);
        return new HomeMapRow(home.HomeId, home.CircuitId, meter?.NetKw ?? (reporting ? kw : null),
            meter.HasValue, eligible, dispatched, constraints.IsConstrained(home.CircuitId));
    }
}
