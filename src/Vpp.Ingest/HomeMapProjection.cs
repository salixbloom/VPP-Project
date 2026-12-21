using Contracts.V1;
using Vpp.Eligibility;
using Vpp.Fleet;
using Vpp.Rules;

namespace Vpp.Ingest;

internal sealed record HomeMapRow(uint HomeId, uint CircuitId, float? NetLoadKw, bool Measured,
    bool Eligible, bool UnderDispatch, bool CircuitConstrained);

internal sealed record HomeMapResponse(long SimTimeSeconds, IReadOnlyList<HomeMapRow> Homes);

internal static class HomeMapProjection
{
    internal static HomeMapResponse Build(DeviceRegistry registry, FleetState fleet, HomeMapState meters,
        CircuitConstraintTracker constraints, RulesProfile profile, long now)
    {
        RegistrySnapshot roster = registry.Snapshot();
        Dictionary<uint, HomeReadings> byHome = new(roster.Homes.Count);
        foreach (DeviceInfo device in roster.Devices.Values)
        {
            if (fleet.Snapshot(device.DeviceId, now) is not { Confidence: > 0 } reading
                || reading.LastSimTimeSeconds > now)
            {
                continue;
            }

            HomeReadings aggregate = byHome.GetValueOrDefault(device.HomeId);
            aggregate.Kw += reading.LastPowerKw;
            aggregate.Reporting = true;
            aggregate.UnderDispatch |= reading.UnderDispatch;
            FacilitySnapshot? facility = FacilitySnapshotBuilder.Build(device, reading);
            aggregate.Eligible |= facility.HasValue && FacilityEligibility.Evaluate(facility.Value, profile).IsEligible;
            byHome[device.HomeId] = aggregate;
        }

        List<HomeMapRow> homes = new(roster.Homes.Count);
        foreach (HomeInfo home in roster.Homes.Values.OrderBy(home => home.CircuitId).ThenBy(home => home.HomeId))
        {
            HomeReadings readings = byHome.GetValueOrDefault(home.HomeId);
            HomeMapState.MeterReading? meter = meters.Latest(home.HomeId, now);
            homes.Add(new HomeMapRow(home.HomeId, home.CircuitId,
                meter?.NetKw ?? (readings.Reporting ? readings.Kw : null),
                meter.HasValue, readings.Eligible, readings.UnderDispatch, constraints.IsConstrained(home.CircuitId)));
        }

        return new HomeMapResponse(now, homes);
    }

    private struct HomeReadings
    {
        internal float Kw;
        internal bool Reporting;
        internal bool Eligible;
        internal bool UnderDispatch;
    }
}
