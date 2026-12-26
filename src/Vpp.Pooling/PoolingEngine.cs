using Vpp.Eligibility;
using Vpp.Fleet;
using Vpp.Rules;

namespace Vpp.Pooling;

/// <summary>
/// Groups eligible devices into per-circuit pools, continuously - <c>PLAN-phase2.md</c> 2.5. Same
/// shape as <see cref="EligibilityEngine"/> (decision 0056) and <see cref="FleetState"/> itself
/// (decision 0054): a pure function of (registry, recorded readings, known constraints, query
/// time, profile), recomputed from scratch on every call rather than a stateful pool that is
/// incrementally "rebalanced". Decision 0057: "keep pools stable when possible" and "rebalance on
/// join/drop/stale" both fall out of this for free - the same inputs always produce the same
/// pools, so nothing moves unless the eligible set itself actually changed.
/// </summary>
public sealed class PoolingEngine(
    DeviceRegistry registry, FleetState fleetState, CircuitConstraintTracker constraints)
{
    /// <summary>
    /// Builds every circuit's pool that currently has at least one eligible device, ordered by
    /// circuit ID. A circuit with no eligible device has nothing to report, the same
    /// "unrepresentable, not omitted as wrong" stance <see cref="EligibilityEngine"/> takes for a
    /// device nothing has ever been heard from.
    /// </summary>
    public IReadOnlyList<Pool> BuildPools(long nowSimTimeSeconds, RulesProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return [.. fleetState.AllSnapshots(nowSimTimeSeconds)
            .Select(snapshot => (Snapshot: snapshot, Device: registry.Find(snapshot.DeviceId)))
            .Where(x => x.Device is not null)
            .Select(x => (
                CircuitId: registry.CircuitFor(x.Device!.DeviceId),
                Facility: FacilitySnapshotBuilder.Build(x.Device, x.Snapshot)))
            .Where(x => x.CircuitId is not null && x.Facility is not null)
            .Select(x => (CircuitId: x.CircuitId!.Value, Facility: x.Facility!.Value))
            .Where(x => FacilityEligibility.Evaluate(x.Facility, profile).IsEligible)
            .GroupBy(x => x.CircuitId, x => x.Facility)
            .OrderBy(group => group.Key)
            .Select(group => ToPool(group.Key, [.. group], profile))];
    }

    /// <summary>
    /// Builds one circuit's pool without looking at the rest of the city, or returns null if no
    /// device on it is eligible. Members keep the device-ID order <see cref="BuildPools"/> gives
    /// them, because equal devices are chosen for dispatch in that order.
    /// </summary>
    public Pool? BuildPool(uint circuitId, long nowSimTimeSeconds, RulesProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        RegistrySnapshot known = registry.Snapshot();
        FacilitySnapshot[] members = [.. known.HomesByCircuit[circuitId]
            .SelectMany(home => known.DevicesByHome[home.HomeId])
            .OrderBy(device => device.DeviceId)
            .Select(device => fleetState.Snapshot(device.DeviceId, nowSimTimeSeconds) is { } snapshot
                ? FacilitySnapshotBuilder.Build(device, snapshot)
                : null)
            .Where(facility => facility is not null)
            .Select(facility => facility!.Value)
            .Where(facility => FacilityEligibility.Evaluate(facility, profile).IsEligible)];

        return members.Length == 0 ? null : ToPool(circuitId, members, profile);
    }

    /// <summary>Judges a circuit's eligible devices as one pool. Needs at least one member.</summary>
    private Pool ToPool(uint circuitId, FacilitySnapshot[] members, RulesProfile profile)
    {
        AggregationResult aggregation = AggregationEligibility.Evaluate(members, profile);
        bool circuitConstrained = constraints.Blocks(circuitId, setpointKw: -1f);
        double largestMemberKw = members.Max(f => f.DeliverableKw);
        bool atRisk = aggregation.IsEligible
            && !circuitConstrained
            && aggregation.EligibleCapacityKw - largestMemberKw < profile.MinimumAggregationKw;

        return new Pool(
            circuitId,
            [.. members.Select(f => f.DeviceId)],
            aggregation,
            circuitConstrained,
            atRisk);
    }
}
