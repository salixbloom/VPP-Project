namespace Vpp.Rules;

/// <summary>
/// Why an aggregation does or does not qualify. Separate from
/// <see cref="EligibilityReason"/> because the failures are different in kind: an aggregation
/// fails on arithmetic over its members, not on its own properties.
/// </summary>
public enum AggregationReason
{
    /// <summary>The aggregation meets every rule in the active profile.</summary>
    Eligible = 0,

    /// <summary>Fewer eligible facilities than the profile's minimum.</summary>
    TooFewFacilities = 1,

    /// <summary>Combined eligible capacity below the profile's minimum.</summary>
    BelowMinimumCapacity = 2,

    /// <summary>The active profile grants no wholesale market access at all.</summary>
    NoWholesaleMarketAccess = 3,
}

/// <summary>
/// The outcome of evaluating a candidate aggregation.
/// </summary>
/// <param name="EligibleFacilityCount">How many members passed facility eligibility.</param>
/// <param name="EligibleCapacityKw">Their combined deliverable capacity, kW.</param>
/// <param name="IsEligible">Whether the aggregation qualifies.</param>
/// <param name="Reasons">Every rule it failed, or <see cref="AggregationReason.Eligible"/>.</param>
public readonly record struct AggregationResult(
    int EligibleFacilityCount,
    double EligibleCapacityKw,
    bool IsEligible,
    IReadOnlyList<AggregationReason> Reasons);

/// <summary>
/// Evaluates a candidate aggregation - <c>PLAN-phase2.md</c> 2.0's eligible-aggregation definition:
/// two or more eligible facilities totalling 100 kW or more. Unchanged between the draft and the
/// enacted text (decision 0052).
/// <para>
/// <b>Only eligible members count, toward both the count and the total.</b> An aggregation of one
/// qualifying battery and fifty ineligible thermostats is an aggregation of one. 2.5 builds on this
/// when it pools, and its property test - "every pool meets the aggregation minimum; only eligible
/// devices are pooled" - is this rule restated.
/// </para>
/// <para>
/// <b>Capacity is summed over what members can deliver, not their nameplates.</b> The enacted
/// delivery test made eligibility a statement about present state, so a 100 kW threshold measured
/// against nameplates would certify an aggregation that cannot deliver 100 kW. That is precisely
/// the over-promising the <c>Chaos</c> category exists to catch.
/// </para>
/// </summary>
public static class AggregationEligibility
{
    /// <summary>
    /// Evaluates a candidate aggregation from its members' snapshots.
    /// </summary>
    /// <param name="facilities">Candidate members.</param>
    /// <param name="profile">The active rules profile.</param>
    /// <returns>The aggregation's eligibility, with the counts it was judged on.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static AggregationResult Evaluate(
        IEnumerable<FacilitySnapshot> facilities, RulesProfile profile)
    {
        ArgumentNullException.ThrowIfNull(facilities);
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.WholesaleMarketAccess)
        {
            return new AggregationResult(0, 0.0, false, [AggregationReason.NoWholesaleMarketAccess]);
        }

        int count = 0;
        double capacityKw = 0.0;

        foreach (FacilitySnapshot facility in facilities)
        {
            if (!FacilityEligibility.Evaluate(facility, profile).IsEligible)
            {
                continue;
            }

            count++;
            capacityKw += facility.DeliverableKw;
        }

        List<AggregationReason> reasons = [];

        if (count < profile.MinimumAggregationFacilities)
        {
            reasons.Add(AggregationReason.TooFewFacilities);
        }

        if (capacityKw < profile.MinimumAggregationKw)
        {
            reasons.Add(AggregationReason.BelowMinimumCapacity);
        }

        return reasons.Count == 0
            ? new AggregationResult(count, capacityKw, true, [AggregationReason.Eligible])
            : new AggregationResult(count, capacityKw, false, reasons);
    }
}
