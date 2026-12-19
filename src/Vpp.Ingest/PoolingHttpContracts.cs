using Vpp.Pooling;

namespace Vpp.Ingest;

/// <summary>
/// HTTP-facing projection of <see cref="Pool"/> - same reasoning as
/// <see cref="EligibilityResultResponse"/>: reason codes render as strings, not raw enum ints.
/// </summary>
internal sealed record PoolResponse(
    uint CircuitId,
    uint[] DeviceIds,
    int EligibleFacilityCount,
    double EligibleCapacityKw,
    bool AggregationEligible,
    string[] AggregationReasons,
    bool CircuitConstrained,
    bool AtRisk,
    bool IsPoolable)
{
    public static PoolResponse From(Pool pool) => new(
        pool.CircuitId,
        [.. pool.DeviceIds],
        pool.Aggregation.EligibleFacilityCount,
        pool.Aggregation.EligibleCapacityKw,
        pool.Aggregation.IsEligible,
        [.. pool.Aggregation.Reasons.Select(r => r.ToString())],
        pool.CircuitConstrained,
        pool.AtRisk,
        pool.IsPoolable);
}
