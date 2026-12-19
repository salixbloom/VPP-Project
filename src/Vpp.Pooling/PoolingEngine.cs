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

        var eligibleByCircuit = fleetState.AllSnapshots(nowSimTimeSeconds)
            .Select(snapshot => (Snapshot: snapshot, Device: registry.Find(snapshot.DeviceId)))
            .Where(x => x.Device is not null)
            .Select(x => (
                CircuitId: registry.CircuitFor(x.Device!.DeviceId),
                Facility: FacilitySnapshotBuilder.Build(x.Device, x.Snapshot)))
            .Where(x => x.CircuitId is not null && x.Facility is not null)
            .Select(x => (CircuitId: x.CircuitId!.Value, Facility: x.Facility!.Value))
            .Where(x => FacilityEligibility.Evaluate(x.Facility, profile).IsEligible)
            .GroupBy(x => x.CircuitId, x => x.Facility)
            .OrderBy(group => group.Key);

        List<Pool> pools = [];
        foreach (var group in eligibleByCircuit)
        {
            FacilitySnapshot[] members = [.. group];
            AggregationResult aggregation = AggregationEligibility.Evaluate(members, profile);
            bool circuitConstrained = constraints.IsConstrained(group.Key);

            // Safe without a default: every group has at least one member by construction (GroupBy
            // never yields an empty group).
            double largestMemberKw = members.Max(f => f.DeliverableKw);
            bool atRisk = aggregation.IsEligible
                && !circuitConstrained
                && aggregation.EligibleCapacityKw - largestMemberKw < profile.MinimumAggregationKw;

            pools.Add(new Pool(
                group.Key,
                [.. members.Select(f => f.DeviceId)],
                aggregation,
                circuitConstrained,
                atRisk));
        }

        return pools;
    }
}
