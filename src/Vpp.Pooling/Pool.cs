using Vpp.Rules;

namespace Vpp.Pooling;

/// <summary>
/// One circuit's candidate pool - <c>PLAN-phase2.md</c> 2.5. Every eligible device on the circuit,
/// grouped because dispatch already addresses a circuit, not an individual device, as its unit
/// (decision 0055's <c>vpp/dispatch/{circuit}</c>): a pool spanning circuits would describe a
/// group this VPP has no way to command as one thing.
/// </summary>
/// <param name="CircuitId">The circuit every member belongs to.</param>
/// <param name="DeviceIds">
/// The pool's members: every device on this circuit <see cref="Rules.FacilityEligibility"/> found
/// eligible right now. An ineligible device on the same circuit is never a member - the same
/// "only eligible members count" rule <see cref="AggregationEligibility"/> itself states.
/// </param>
/// <param name="Aggregation">
/// The eligible-aggregation verdict over <see cref="DeviceIds"/> - <c>PLAN-phase2.md</c> 2.0's
/// two-or-more-facilities, 100 kW minimum, decided by <see cref="Rules.AggregationEligibility"/>
/// itself rather than re-implemented here.
/// </param>
/// <param name="CircuitConstrained">
/// Whether the circuit is currently known to be under a <c>GridConstraint</c>. Decision 0057:
/// this is the only grid-safety signal the VPP can see at all - <c>Contracts</c> carries no
/// absolute circuit rating or continuous loading figure, only a loading <i>fraction</i> published
/// on transitions. A constrained circuit's pool is not poolable regardless of what
/// <see cref="Aggregation"/> says; see <see cref="IsPoolable"/>.
/// </param>
/// <param name="AtRisk">
/// Whether losing this pool's single largest contributor would drop it below the minimum
/// aggregation capacity. Only meaningful when <see cref="Aggregation"/> is already eligible -
/// an already-ineligible pool has nothing left to "risk" losing.
/// </param>
public readonly record struct Pool(
    uint CircuitId,
    IReadOnlyList<uint> DeviceIds,
    AggregationResult Aggregation,
    bool CircuitConstrained,
    bool AtRisk)
{
    /// <summary>
    /// Whether this pool may be offered for dispatch right now: an eligible aggregation on a
    /// circuit that is not currently constrained.
    /// </summary>
    public bool IsPoolable => Aggregation.IsEligible && !CircuitConstrained;
}
