namespace Vpp.Rules;

/// <summary>
/// The wholesale products Section 2108 opens to qualifying aggregations.
/// <para>
/// <b>Values are a contract</b> - they appear in bids, awards and ledger entries. Append, never
/// reorder.
/// </para>
/// </summary>
public enum MarketProduct
{
    /// <summary>Energy, day-ahead or real-time.</summary>
    Energy = 0,

    /// <summary>Capacity, as an annual commitment with performance obligations.</summary>
    Capacity = 1,

    /// <summary>Ancillary services - regulation and synchronized reserves.</summary>
    AncillaryServices = 2,
}

/// <summary>
/// Why a distribution utility blocked a dispatch. The enacted text limits vetoes to what is
/// "reasonably necessary for safety and reliability", so recording the stated reason is what makes
/// the limit auditable - <c>PLAN-phase2.md</c> 2.7 logs every veto for exactly that later check.
/// </summary>
public enum UtilityVetoReason
{
    /// <summary>An immediate safety hazard.</summary>
    Safety = 0,

    /// <summary>A reliability limit - thermal loading, voltage, protection coordination.</summary>
    Reliability = 1,

    /// <summary>A commercial or tariff objection. Not a permitted ground.</summary>
    Commercial = 2,

    /// <summary>Anything else, including an unstated reason. Not a permitted ground.</summary>
    Other = 3,
}

/// <summary>
/// Identifies a service paid for in a settlement interval, for the double-compensation test.
/// </summary>
/// <param name="Product">Which wholesale product.</param>
/// <param name="IntervalStartSeconds">Sim time at the start of the interval (decision 0003).</param>
public readonly record struct ServiceInterval(MarketProduct Product, long IntervalStartSeconds);

/// <summary>
/// The market-access and compensation rules of Section 2108 - <c>PLAN-phase2.md</c> 2.0's remaining
/// clauses, beyond facility and aggregation eligibility.
/// <para>
/// These read as near-trivial predicates over a profile, and that is the point: the phase's
/// standing rule is that regulatory rules are configuration rather than code, so each rule is a
/// field on <see cref="RulesProfile"/> and the function here only applies it. A
/// <c>Regulatory</c> test can then assert the rule itself, rather than assert the absence of code
/// that would break it.
/// </para>
/// </summary>
public static class MarketParticipationRules
{
    /// <summary>Every product a qualifying aggregation may enter.</summary>
    public static IReadOnlyList<MarketProduct> OpenProducts { get; } =
        [MarketProduct.Energy, MarketProduct.Capacity, MarketProduct.AncillaryServices];

    /// <summary>
    /// Whether an aggregation may enter a product at all under this profile.
    /// </summary>
    /// <param name="product">The product.</param>
    /// <param name="profile">The active profile.</param>
    /// <returns><c>true</c> if the profile opens this product.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static bool IsProductOpen(MarketProduct product, RulesProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return profile.WholesaleMarketAccess && OpenProducts.Contains(product);
    }

    /// <summary>
    /// Whether capacity participation may be refused because the aggregation is not in the energy
    /// market. The enacted text bars conditioning one on the other.
    /// </summary>
    /// <param name="profile">The active profile.</param>
    /// <param name="participatesInEnergy">Whether it also bids energy.</param>
    /// <returns><c>true</c> if capacity participation is permitted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static bool MayParticipateInCapacity(RulesProfile profile, bool participatesInEnergy)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!IsProductOpen(MarketProduct.Capacity, profile))
        {
            return false;
        }

        // The condition is only ever a bar when the aggregation is NOT in the energy market; a
        // profile that permits conditioning still admits one that is.
        return participatesInEnergy || !profile.CapacityMayRequireEnergyParticipation;
    }

    /// <summary>
    /// Whether paying both a wholesale market and a state program would be prohibited double
    /// compensation.
    /// <para>
    /// <b>The test is "same service in the same interval", and both halves matter.</b> A battery
    /// credited at retail for exported energy can still earn wholesale capacity and ancillary
    /// revenue - that is the bill's own example, and <c>PLAN-phase2.md</c> 3.7 makes it a
    /// <c>Regulatory</c> test. Collapsing the test to "paid twice" would wrongly exclude it.
    /// </para>
    /// </summary>
    /// <param name="profile">The active profile.</param>
    /// <param name="wholesale">The wholesale service and interval.</param>
    /// <param name="stateProgram">The state-program service and interval.</param>
    /// <returns><c>true</c> if the combination is prohibited.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static bool IsProhibitedDoubleCompensation(
        RulesProfile profile, ServiceInterval wholesale, ServiceInterval stateProgram)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.DoubleCompensationAllowed)
        {
            return false;
        }

        return wholesale.Product == stateProgram.Product
            && wholesale.IntervalStartSeconds == stateProgram.IntervalStartSeconds;
    }

    /// <summary>
    /// Whether a utility's stated veto ground is permitted under this profile.
    /// </summary>
    /// <param name="profile">The active profile.</param>
    /// <param name="reason">The utility's stated reason.</param>
    /// <returns><c>true</c> if the veto is permitted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static bool IsPermittedUtilityVeto(RulesProfile profile, UtilityVetoReason reason)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.UtilityMayBlockBeyondSafetyAndReliability)
        {
            return true;
        }

        return reason is UtilityVetoReason.Safety or UtilityVetoReason.Reliability;
    }

    /// <summary>
    /// Whether a utility's refusal to interconnect is permitted, given how long it has taken.
    /// <para>
    /// The enacted text requires interconnection "in a timely way" and names no number, so
    /// <see cref="RulesProfile.InterconnectionDeadlineDays"/> is this project's assumption rather
    /// than a quoted threshold - stated here so nobody reads 90 days as statutory.
    /// </para>
    /// </summary>
    /// <param name="profile">The active profile.</param>
    /// <param name="daysWaiting">How long the facility has been waiting.</param>
    /// <returns><c>true</c> if continuing to refuse is permitted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static bool MayRefuseInterconnection(RulesProfile profile, int daysWaiting)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // No deadline means no duty: the utility may refuse indefinitely, which is the
        // SpokaneToday case.
        return profile.InterconnectionDeadlineDays is not { } deadline || daysWaiting < deadline;
    }

    /// <summary>
    /// Whether a utility's refusal to let a facility export is permitted.
    /// <para>
    /// Separate from the dispatch veto because it bites earlier and harder: a battery confined to
    /// self-consumption keeps its nameplate and loses most of its wholesale energy value, so a
    /// profile that allowed this would quietly gut the counterfactual rather than fail a test.
    /// </para>
    /// </summary>
    /// <param name="profile">The active profile.</param>
    /// <returns><c>true</c> if refusing export is permitted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static bool MayRefuseExport(RulesProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return !profile.MustAllowExports;
    }

    /// <summary>
    /// Whether a utility may refuse the aggregation's market telemetry. The enacted text bars
    /// metering requirements "beyond the statutory definitions", so a facility meeting the
    /// definition cannot be turned away on telemetry grounds.
    /// </summary>
    /// <param name="profile">The active profile.</param>
    /// <param name="meetsStatutoryMetering">
    /// Whether the facility's metering meets the eligible-facility definition.
    /// </param>
    /// <returns><c>true</c> if refusing the telemetry is permitted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static bool MayRefuseMarketTelemetry(RulesProfile profile, bool meetsStatutoryMetering)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.MustAcceptMarketTelemetry)
        {
            return true;
        }

        // The duty only protects a facility that actually meets the definition. One that does not
        // is refused for failing the definition, not for the utility's own added requirements.
        return !meetsStatutoryMetering;
    }

    /// <summary>
    /// Whether market access is in effect on a given date.
    /// <para>
    /// Decision 0052: <see cref="RulesProfile.MarketAccessEffectiveDate"/> is unset by default, so
    /// counterfactual studies get access throughout. A rollout-timing study sets it to the enacted
    /// date and gets the real phase-in without a code change.
    /// </para>
    /// </summary>
    /// <param name="profile">The active profile.</param>
    /// <param name="date">The date in question.</param>
    /// <returns><c>true</c> if access is available then.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static bool IsMarketAccessInEffect(RulesProfile profile, DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.WholesaleMarketAccess)
        {
            return false;
        }

        return profile.MarketAccessEffectiveDate is not { } effective || date >= effective;
    }
}
