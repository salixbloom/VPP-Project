using Contracts.V1;
using Vpp.Dispatch;
using Vpp.Fleet;
using Vpp.Pooling;
using Vpp.Rules;

namespace Vpp.Ingest;

internal sealed record MarketCircuitCandidate(uint CircuitId, float AvailableKw, float RatedKw,
    double? MeteredLoadKw, IReadOnlyList<uint> DeviceIds);
internal sealed record MarketCandidateFeed(string Profile, long SimTimeSeconds, IReadOnlyList<MarketCircuitCandidate> Circuits);

/// <summary>Live, duration-specific capacity after the dispatcher's enrollment and reserve checks.</summary>
internal sealed class MarketCandidates(DeviceRegistry registry, FleetState fleet, EventHistory history,
    PoolingEngine pooling, CircuitConstraintTracker constraints, HomeMapState meters, ClockTracker clock, RulesProfile profile)
{
    internal MarketCandidateFeed Read(uint duration, bool energyOnly = false, bool includeMeteredLoad = true)
    {
        long now = clock.SimTimeSeconds;
        RegistrySnapshot roster = registry.Snapshot();
        Dictionary<uint, IReadOnlyList<uint>> groups = profile.WholesaleMarketAccess
            ? pooling.BuildPools(now, profile).Where(pool => pool.IsPoolable)
                .ToDictionary(pool => pool.CircuitId, pool => pool.DeviceIds)
            : roster.Devices.Values.Where(device => device.Kind == DeviceKind.Battery && device.Enrolled)
                .Where(device => roster.Homes.ContainsKey(device.HomeId))
                .GroupBy(device => roster.Homes[device.HomeId].CircuitId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<uint>)[.. group.Select(device => device.DeviceId)]);
        List<MarketCircuitCandidate> candidates = [];
        foreach ((uint circuit, IReadOnlyList<uint> deviceIds) in groups.OrderBy(pair => pair.Key))
        {
            if (constraints.Blocks(circuit, setpointKw: -1f))
            {
                continue;
            }

            float available = 0, rated = 0;
            List<uint> eligible = [];
            foreach (uint id in deviceIds)
            {
                if (!roster.Devices.TryGetValue(id, out DeviceInfo? device)
                    || fleet.Snapshot(id, now) is not { } snapshot || snapshot.IsFromAnotherRun(now)
                    || (energyOnly && roster.DevicesByHome[device.HomeId].Any(item => item.Kind == DeviceKind.SolarPv)))
                {
                    continue;
                }

                float kw = Dispatcher.AvailableDischargeKw(device, snapshot, duration);
                if (kw > 0 && EnrollmentValidator.Validate(device, snapshot, history, -kw, now, duration)
                    == DenialReason.None)
                {
                    available += kw;
                    rated += device.MaxDischargeKw;
                    eligible.Add(id);
                }
            }

            double? load = null;
            if (!profile.WholesaleMarketAccess && includeMeteredLoad)
            {
                double sum = 0;
                bool complete = true;
                foreach (HomeInfo home in roster.HomesByCircuit[circuit])
                {
                    if (meters.Latest(home.HomeId, now) is { } meter)
                    {
                        sum += meter.NetKw;
                    }
                    else
                    {
                        complete = false;
                    }
                }

                load = complete ? sum : null;
            }

            if (available > 0 && (!profile.WholesaleMarketAccess
                || (available >= profile.MinimumAggregationKw && eligible.Count >= profile.MinimumAggregationFacilities)))
            {
                candidates.Add(new(circuit, available, rated, load, eligible));
            }
        }

        return new(profile.Name, now, candidates);
    }
}
