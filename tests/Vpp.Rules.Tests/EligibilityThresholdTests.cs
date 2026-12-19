using Contracts.V1;
using Shouldly;
using Vpp.Rules;
using Xunit;

namespace Vpp.Rules.Tests;

/// <summary>
/// <c>PLAN-phase2.md</c> 2.0's <c>Regulatory</c> tests: "table-driven tests for every eligibility
/// rule, at, just below and just above each threshold", and "each test names the rule section it
/// encodes".
/// <para>
/// <b>Every case here names its rule in the theory data</b>, so a failure reads as the rule that
/// broke rather than as a number that moved. That is the whole purpose of the category: when the
/// statute or a FERC tariff changes a threshold, the failing test says which clause changed.
/// </para>
/// </summary>
[Trait("Category", "Regulatory")]
public sealed class EligibilityThresholdTests
{
    /// <summary>A facility that passes every rule, so a single field can be varied against it.</summary>
    private static FacilitySnapshot Qualifying(double ratedKw = 7.0, double deliverableKw = 7.0) =>
        new(
            DeviceId: 1,
            Kind: DeviceKind.Battery,
            RatedKw: ratedKw,
            BehindRetailMeter: true,
            DispatchableOnSignal: true,
            HasSettlementGradeMetering: true,
            SecondsToDeliver: 60,
            DeliverableKw: deliverableKw,
            Enrolled: true,
            ReadingIsFresh: true);

    /// <summary>
    /// Section 2108, eligible facility - rated capacity. The enacted text reads "not less than
    /// 5 kilowatts and not more than 5 megawatts"; the September 30 draft had no ceiling
    /// (decision 0052), so the megawatt rows are the ones that would have passed against the draft.
    /// </summary>
    [Theory]
    [InlineData("2108 eligible facility: >= 5 kW", 4.99, false, EligibilityReason.BelowMinimumRating)]
    [InlineData("2108 eligible facility: >= 5 kW", 5.00, true, EligibilityReason.Eligible)]
    [InlineData("2108 eligible facility: >= 5 kW", 5.01, true, EligibilityReason.Eligible)]
    [InlineData("2108 eligible facility: <= 5 MW", 4_999.99, true, EligibilityReason.Eligible)]
    [InlineData("2108 eligible facility: <= 5 MW", 5_000.00, true, EligibilityReason.Eligible)]
    [InlineData("2108 eligible facility: <= 5 MW", 5_000.01, false, EligibilityReason.AboveMaximumRating)]
    public void Facility_rating_bounds(string rule, double ratedKw, bool expected, EligibilityReason reason)
    {
        EligibilityResult result = FacilityEligibility.Evaluate(
            Qualifying(ratedKw, deliverableKw: ratedKw), RulesProfile.RtoBaaja2108);

        result.IsEligible.ShouldBe(expected, $"{rule} at {ratedKw} kW");
        result.Reasons.ShouldContain(reason, $"{rule} at {ratedKw} kW");
    }

    /// <summary>
    /// Section 2108, eligible facility - the enacted delivery test, at and either side of 15
    /// minutes. The draft said "brought online within"; the enacted text says "deliver electricity
    /// within" (decision 0052). This test pins the deadline; the interpretation of *how much* is
    /// pinned separately below.
    /// </summary>
    [Theory]
    [InlineData("2108 eligible facility: deliver within 15 minutes", 899, true)]
    [InlineData("2108 eligible facility: deliver within 15 minutes", 900, true)]
    [InlineData("2108 eligible facility: deliver within 15 minutes", 901, false)]
    public void Delivery_deadline(string rule, int secondsToDeliver, bool expected)
    {
        FacilitySnapshot facility = Qualifying() with { SecondsToDeliver = secondsToDeliver };

        EligibilityResult result = FacilityEligibility.Evaluate(facility, RulesProfile.RtoBaaja2108);

        result.IsEligible.ShouldBe(expected, $"{rule} at {secondsToDeliver} s");

        if (!expected)
        {
            result.Reasons.ShouldContain(EligibilityReason.TooSlowToDeliver, rule);
        }
    }

    /// <summary>
    /// Section 2108, eligible aggregation - "two or more such facilities with a combined capacity
    /// of at least 100 kilowatts". Unchanged between draft and enacted text.
    /// </summary>
    [Theory]
    [InlineData("2108 eligible aggregation: >= 100 kW", 99.9, 2, false)]
    [InlineData("2108 eligible aggregation: >= 100 kW", 100.0, 2, true)]
    [InlineData("2108 eligible aggregation: >= 100 kW", 100.1, 2, true)]
    public void Aggregation_capacity_minimum(string rule, double totalKw, int facilities, bool expected)
    {
        double each = totalKw / facilities;
        FacilitySnapshot[] members =
            [.. Enumerable.Range(0, facilities).Select(i => Qualifying(each, each) with { DeviceId = (uint)i })];

        AggregationResult result = AggregationEligibility.Evaluate(members, RulesProfile.RtoBaaja2108);

        result.IsEligible.ShouldBe(expected, $"{rule} at {totalKw} kW across {facilities}");

        if (!expected)
        {
            result.Reasons.ShouldContain(AggregationReason.BelowMinimumCapacity, rule);
        }
    }

    /// <summary>
    /// Section 2108, eligible aggregation - "two or more". One facility of any size is not an
    /// aggregation, which is a separate failure from being under 100 kW.
    /// </summary>
    [Theory]
    [InlineData("2108 eligible aggregation: two or more facilities", 1, false)]
    [InlineData("2108 eligible aggregation: two or more facilities", 2, true)]
    [InlineData("2108 eligible aggregation: two or more facilities", 3, true)]
    public void Aggregation_facility_minimum(string rule, int facilities, bool expected)
    {
        // 60 kW each, so the capacity minimum is met from two members up and cannot mask the count.
        FacilitySnapshot[] members =
            [.. Enumerable.Range(0, facilities).Select(i => Qualifying(60.0, 60.0) with { DeviceId = (uint)i })];

        AggregationResult result = AggregationEligibility.Evaluate(members, RulesProfile.RtoBaaja2108);

        result.IsEligible.ShouldBe(expected, $"{rule} with {facilities}");

        if (!expected)
        {
            result.Reasons.ShouldContain(AggregationReason.TooFewFacilities, rule);
        }
    }

    /// <summary>
    /// Section 2108, eligible facility - the remaining definitional clauses, each failed in
    /// isolation against an otherwise-qualifying facility.
    /// </summary>
    [Theory]
    [InlineData("2108 eligible facility: behind a retail meter", EligibilityReason.NotBehindRetailMeter)]
    [InlineData("2108 eligible facility: dispatchable on signal", EligibilityReason.NotDispatchableOnSignal)]
    [InlineData("2108 eligible facility: metering sufficient to dispatch and settle", EligibilityReason.InsufficientMetering)]
    public void Definitional_clauses(string rule, EligibilityReason reason)
    {
        FacilitySnapshot facility = reason switch
        {
            EligibilityReason.NotBehindRetailMeter => Qualifying() with { BehindRetailMeter = false },
            EligibilityReason.NotDispatchableOnSignal => Qualifying() with { DispatchableOnSignal = false },
            EligibilityReason.InsufficientMetering => Qualifying() with { HasSettlementGradeMetering = false },
            _ => throw new InvalidOperationException($"No case for {reason}"),
        };

        EligibilityResult result = FacilityEligibility.Evaluate(facility, RulesProfile.RtoBaaja2108);

        result.IsEligible.ShouldBeFalse(rule);
        result.Reasons.ShouldContain(reason, rule);
    }

    /// <summary>
    /// <c>PLAN-phase2.md</c> 2.4: "every ineligible device has at least one reason code." Asserted
    /// over every single-clause failure above plus the compound case, because a reasonless
    /// rejection is unexplainable on the dashboard and unauditable afterwards.
    /// </summary>
    [Fact]
    public void Every_ineligible_facility_carries_a_reason()
    {
        FacilitySnapshot[] failures =
        [
            Qualifying(4.0, 4.0),
            Qualifying(6_000.0, 6_000.0),
            Qualifying() with { BehindRetailMeter = false },
            Qualifying() with { DispatchableOnSignal = false },
            Qualifying() with { HasSettlementGradeMetering = false },
            Qualifying() with { Enrolled = false },
            Qualifying() with { ReadingIsFresh = false },
            Qualifying() with { SecondsToDeliver = 1_000 },
            Qualifying(7.0, 0.0),
            Qualifying() with { Kind = DeviceKind.BaseLoad },

            // Compound: below rating, unenrolled and unmetered at once.
            Qualifying(1.0, 1.0) with { Enrolled = false, HasSettlementGradeMetering = false },
        ];

        foreach (FacilitySnapshot facility in failures)
        {
            EligibilityResult result = FacilityEligibility.Evaluate(facility, RulesProfile.RtoBaaja2108);

            result.IsEligible.ShouldBeFalse();
            result.Reasons.ShouldNotBeEmpty("an ineligible facility must say why");
            result.Reasons.ShouldNotContain(EligibilityReason.Eligible);
        }
    }

    /// <summary>
    /// Compound failures report <b>all</b> their reasons, not just the first. A dashboard showing
    /// only "below minimum rating" for a device that is also unenrolled would send someone to fix
    /// the wrong thing.
    /// </summary>
    [Fact]
    public void Compound_failures_report_every_reason()
    {
        FacilitySnapshot facility = Qualifying(1.0, 1.0) with
        {
            Enrolled = false,
            HasSettlementGradeMetering = false,
        };

        EligibilityResult result = FacilityEligibility.Evaluate(facility, RulesProfile.RtoBaaja2108);

        result.Reasons.ShouldContain(EligibilityReason.BelowMinimumRating);
        result.Reasons.ShouldContain(EligibilityReason.NotEnrolled);
        result.Reasons.ShouldContain(EligibilityReason.InsufficientMetering);
    }
}
