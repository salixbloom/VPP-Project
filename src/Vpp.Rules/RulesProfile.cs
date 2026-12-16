namespace Vpp.Rules;

/// <summary>
/// Which interpretation of the enacted "deliver electricity within 15 minutes" test a profile uses.
/// <para>
/// Decision 0052: the statute does not say <i>how much</i> electricity, and the two readings select
/// different fleets. This is a flag rather than a constant precisely so the strict reading is a
/// parameter sweep in <c>PLAN-phase2.md</c> 5.4's rule-sensitivity study and not a rewrite.
/// </para>
/// </summary>
public enum DeliveryTest
{
    /// <summary>
    /// Any dispatchable reduction within 15 minutes qualifies. The permissive reading, chosen by
    /// the owner, which keeps thermostats and water heaters in scope.
    /// </summary>
    AnyDispatchableReduction = 0,

    /// <summary>
    /// The facility must deliver its full rated capacity within 15 minutes. The strict reading,
    /// which in practice admits batteries and little else.
    /// </summary>
    FullRatedCapacity = 1,
}

/// <summary>
/// A versioned set of regulatory rules - <c>PLAN-phase2.md</c> 2.0.
/// <para>
/// <b>Rules are configuration, not code.</b> That is one of the phase's standing rules, and the
/// reason is auditability: when a threshold moves, the failing <c>Regulatory</c> tests name exactly
/// which rule changed. Nothing in the eligibility evaluators hard-codes 5 kW or 100 kW; they read
/// these fields.
/// </para>
/// <para>
/// <b><see cref="Version"/> is part of the audit trail.</b> <c>PLAN-phase2.md</c> 3.7 requires every
/// ledger entry to link to the rule version that produced it, so this value is written into
/// settlement records and must change whenever any field below changes.
/// </para>
/// </summary>
public sealed record RulesProfile
{
    /// <summary>Identifier for this profile, used in logs, reason codes and ledger entries.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Version of the rule set. Increment on any change to any field, because settlement records
    /// reference it to explain why a payment was computed the way it was.
    /// </summary>
    public required int Version { get; init; }

    /// <summary>
    /// Whether this profile grants access to organized wholesale markets at all. False for
    /// <see cref="SpokaneToday"/>, which is the whole point of the counterfactual: the comparison
    /// is between a world with market access and a world without it.
    /// </summary>
    public required bool WholesaleMarketAccess { get; init; }

    /// <summary>Minimum rated capacity for a qualifying facility, kW.</summary>
    public required double MinimumFacilityKw { get; init; }

    /// <summary>
    /// Maximum rated capacity for a qualifying facility, kW.
    /// <para>
    /// <b>Added by the enacted text</b> - the September 30 draft had no ceiling (decision 0052).
    /// It will not bind on a residential fleet, and it is encoded anyway: a rule that happens not
    /// to bite is still the rule, and Phase 5's adoption sweeps may reach it with aggregated
    /// community storage.
    /// </para>
    /// </summary>
    public required double MaximumFacilityKw { get; init; }

    /// <summary>Minimum number of facilities in a qualifying aggregation.</summary>
    public required int MinimumAggregationFacilities { get; init; }

    /// <summary>Minimum combined capacity of a qualifying aggregation, kW.</summary>
    public required double MinimumAggregationKw { get; init; }

    /// <summary>
    /// How quickly a facility must deliver, seconds. The enacted text says 15 minutes.
    /// </summary>
    public required int DeliveryDeadlineSeconds { get; init; }

    /// <summary>Which reading of the delivery test applies. See <see cref="DeliveryTest"/>.</summary>
    public required DeliveryTest DeliveryTest { get; init; }

    /// <summary>
    /// Whether a smart thermostat counts as an "other resource" under the eligible-facility
    /// definition. An open interpretation that <c>PLAN-phase2.md</c> 2.0 asks to be a flag; 5.4
    /// sweeps it, because it moves eligible capacity substantially.
    /// </summary>
    public required bool ThermostatsAreEligibleResources { get; init; }

    /// <summary>
    /// Whether standalone solar - generation with no storage behind it - counts as an eligible
    /// facility. The other open interpretation 2.0 names.
    /// </summary>
    public required bool StandaloneSolarIsEligible { get; init; }

    /// <summary>
    /// Whether capacity-market participation may be conditioned on energy-market participation.
    /// The enacted text bars this, so it is false under
    /// <see cref="RtoBaaja2108"/>; it exists as a field so a <c>Regulatory</c> test can assert the
    /// bar rather than assert the absence of code.
    /// </summary>
    public required bool CapacityMayRequireEnergyParticipation { get; init; }

    /// <summary>
    /// Whether a facility may be paid by both a wholesale market and a state program for the same
    /// service in the same interval. Barred by the enacted text.
    /// </summary>
    public required bool DoubleCompensationAllowed { get; init; }

    /// <summary>
    /// Whether a distribution utility may block dispatch for reasons other than safety and
    /// reliability. Barred by the enacted text, which limits vetoes to what is "reasonably
    /// necessary for safety and reliability".
    /// </summary>
    public required bool UtilityMayBlockBeyondSafetyAndReliability { get; init; }

    /// <summary>
    /// A modelled interconnection deadline in days, or <c>null</c> for none.
    /// <para>
    /// <b>This is NOT a Section 2108 figure, and defaults to null under both profiles.</b> An
    /// earlier version of this field defaulted to 90 days on the strength of law-firm summaries
    /// paraphrasing the duty as interconnecting "in a timely way". Checking further: the section
    /// imposes <b>no interconnection deadline at all</b> - no number and no timeframe. Its duty is
    /// qualitative, barring a utility from <i>blocking</i> or <i>unreasonably conditioning</i>
    /// market participation, and interconnection timing is left to <b>state law and state
    /// regulation</b> rather than FERC. A 90-day default therefore had the model enforcing a
    /// federal rule that does not exist.
    /// </para>
    /// <para>
    /// The field survives because a Washington-specific study may want a WUTC-derived timeline, and
    /// 5.4 can sweep it. Anything set here is a <b>state-regulation assumption</b> and must be
    /// labelled as such in any result that depends on it - never as Section 2108.
    /// </para>
    /// </summary>
    public int? InterconnectionDeadlineDays { get; init; }

    /// <summary>
    /// Whether the utility must allow a qualifying facility to export. False lets a utility confine
    /// a battery to self-consumption, which removes most of its wholesale energy value - so this is
    /// one of the levers that makes the two profiles differ.
    /// </summary>
    public required bool MustAllowExports { get; init; }

    /// <summary>
    /// Whether the utility must accept market telemetry from the aggregation. The enacted text bars
    /// a utility from imposing metering requirements "beyond the statutory definitions", so under
    /// <see cref="RtoBaaja2108"/> a facility that meets the definition cannot be refused for its
    /// telemetry.
    /// </summary>
    public required bool MustAcceptMarketTelemetry { get; init; }

    /// <summary>
    /// The date market access becomes available, or <c>null</c> for "available throughout".
    /// <para>
    /// <b>Decision 0052, recorded as an assumption.</b> The enacted prohibitions take effect 18
    /// months after the 2026-12-03 signing, roughly 2028-06-03. The headline studies replay June
    /// 2021 and January 2024, so enforcing that date as a gate would make every study return zero.
    /// <c>RtoBaaja2108</c> is a <i>counterfactual</i> - it asks what a VPP would have been worth had
    /// access existed - and the rollout schedule is a fact about the real transition, not about the
    /// counterfactual world. The real date is kept here so a future rollout-timing study can set it
    /// rather than rediscover it.
    /// </para>
    /// </summary>
    public DateOnly? MarketAccessEffectiveDate { get; init; }

    /// <summary>
    /// Spokane as it is: no RTO, no wholesale market access for home devices. The utility runs its
    /// own program. Eligibility thresholds still exist because the utility program uses them, but
    /// nothing here reaches a wholesale market.
    /// </summary>
    public static RulesProfile SpokaneToday { get; } = new()
    {
        Name = nameof(SpokaneToday),
        Version = 1,
        WholesaleMarketAccess = false,
        MinimumFacilityKw = 0.0,
        MaximumFacilityKw = double.PositiveInfinity,
        MinimumAggregationFacilities = 1,
        MinimumAggregationKw = 0.0,
        DeliveryDeadlineSeconds = 15 * 60,
        DeliveryTest = DeliveryTest.AnyDispatchableReduction,
        ThermostatsAreEligibleResources = true,
        StandaloneSolarIsEligible = true,
        CapacityMayRequireEnergyParticipation = false,
        DoubleCompensationAllowed = false,
        UtilityMayBlockBeyondSafetyAndReliability = true,
        InterconnectionDeadlineDays = null,
        MustAllowExports = false,
        MustAcceptMarketTelemetry = false,
        MarketAccessEffectiveDate = null,
    };

    /// <summary>
    /// The counterfactual: Spokane inside a PJM-style RTO with BAAJA Section 2108 market access.
    /// Encodes the <b>enacted</b> text, not the September 30 draft - see decision 0052 for the three
    /// differences and for the two interpretations settled there.
    /// </summary>
    public static RulesProfile RtoBaaja2108 { get; } = new()
    {
        Name = nameof(RtoBaaja2108),
        Version = 1,
        WholesaleMarketAccess = true,
        MinimumFacilityKw = 5.0,
        MaximumFacilityKw = 5_000.0,
        MinimumAggregationFacilities = 2,
        MinimumAggregationKw = 100.0,
        DeliveryDeadlineSeconds = 15 * 60,
        DeliveryTest = DeliveryTest.AnyDispatchableReduction,
        ThermostatsAreEligibleResources = true,
        StandaloneSolarIsEligible = false,
        CapacityMayRequireEnergyParticipation = false,
        DoubleCompensationAllowed = false,
        UtilityMayBlockBeyondSafetyAndReliability = false,
        InterconnectionDeadlineDays = null,
        MustAllowExports = true,
        MustAcceptMarketTelemetry = true,
        MarketAccessEffectiveDate = null,
    };

    /// <summary>Both shipped profiles, for tests and configuration listings.</summary>
    public static IReadOnlyList<RulesProfile> All { get; } = [SpokaneToday, RtoBaaja2108];

    /// <summary>Throws if any field is outside its physical or logical range.</summary>
    /// <exception cref="InvalidOperationException">The profile is not self-consistent.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new InvalidOperationException("A rules profile needs a name; it is written into ledger entries.");
        }

        if (Version <= 0)
        {
            throw new InvalidOperationException(
                $"{Name}: version must be positive. Settlement records reference it, so version 0 " +
                "would make an entry's rule provenance unrecoverable.");
        }

        if (MinimumFacilityKw < 0.0)
        {
            throw new InvalidOperationException($"{Name}: minimum facility rating cannot be negative.");
        }

        if (MaximumFacilityKw <= MinimumFacilityKw)
        {
            throw new InvalidOperationException(
                $"{Name}: maximum facility rating ({MaximumFacilityKw} kW) must exceed the minimum " +
                $"({MinimumFacilityKw} kW), or no facility can ever qualify.");
        }

        if (MinimumAggregationFacilities < 1)
        {
            throw new InvalidOperationException(
                $"{Name}: an aggregation needs at least one facility.");
        }

        if (MinimumAggregationKw < 0.0)
        {
            throw new InvalidOperationException($"{Name}: minimum aggregation capacity cannot be negative.");
        }

        if (DeliveryDeadlineSeconds <= 0)
        {
            throw new InvalidOperationException(
                $"{Name}: the delivery deadline must be positive. Zero would make every facility " +
                "ineligible rather than disabling the test.");
        }

        if (InterconnectionDeadlineDays is { } days && days <= 0)
        {
            throw new InvalidOperationException(
                $"{Name}: an interconnection deadline of {days} days is not a deadline. Use null to " +
                "express that the utility has no interconnection duty at all.");
        }

        if (WholesaleMarketAccess && !MustAllowExports)
        {
            throw new InvalidOperationException(
                $"{Name}: wholesale market access without an export duty describes a facility that " +
                "may bid energy it is not permitted to deliver. The enacted text requires utilities " +
                "to allow exports, so the combination cannot occur under Section 2108.");
        }

        // A profile that grants no market access but bars double compensation is coherent - the
        // utility program still should not stack with itself. The reverse is not: allowing double
        // compensation only matters where there are two payers to stack.
        if (DoubleCompensationAllowed && !WholesaleMarketAccess)
        {
            throw new InvalidOperationException(
                $"{Name}: double compensation can only arise where wholesale market access exists, " +
                "so allowing it without that access describes a situation that cannot occur.");
        }
    }
}
