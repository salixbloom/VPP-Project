using Contracts.V1;
using Shouldly;
using Vpp.Rules;
using Xunit;

namespace Vpp.Rules.Tests;

/// <summary>
/// <c>PLAN-phase2.md</c> 2.0's open interpretations and decision 0052's delivery-test reading.
/// <para>
/// These flags exist because the statute is genuinely ambiguous, and 5.4 sweeps them as a
/// rule-sensitivity study. The tests here pin what each flag does <b>and</b> what it must not touch
/// - a flag with collateral effects would make that study uninterpretable.
/// </para>
/// </summary>
[Trait("Category", "Regulatory")]
public sealed class InterpretationFlagTests
{
    private static FacilitySnapshot Facility(DeviceKind kind, double deliverableKw = 7.0) =>
        new(
            DeviceId: 1,
            Kind: kind,
            RatedKw: 7.0,
            BehindRetailMeter: true,
            DispatchableOnSignal: true,
            HasSettlementGradeMetering: true,
            SecondsToDeliver: 60,
            DeliverableKw: deliverableKw,
            Enrolled: true,
            ReadingIsFresh: true);

    /// <summary>
    /// <c>PLAN-phase2.md</c> 2.0: "toggling the thermostat flag changes eligibility for thermostats
    /// and nothing else." The negative half is the point - a flag that also moved batteries would
    /// confound 5.4's sweep.
    /// </summary>
    [Fact]
    public void Thermostat_flag_moves_thermostats_and_nothing_else()
    {
        RulesProfile on = RulesProfile.RtoBaaja2108 with { ThermostatsAreEligibleResources = true };
        RulesProfile off = RulesProfile.RtoBaaja2108 with { ThermostatsAreEligibleResources = false };

        foreach (DeviceKind kind in new[] { DeviceKind.HeatPump, DeviceKind.WaterHeater })
        {
            FacilityEligibility.Evaluate(Facility(kind), on).IsEligible
                .ShouldBeTrue($"{kind} qualifies as an \"other resource\" when the flag is on");

            EligibilityResult offResult = FacilityEligibility.Evaluate(Facility(kind), off);
            offResult.IsEligible.ShouldBeFalse($"{kind} is not a named resource when the flag is off");
            offResult.Reasons.ShouldContain(EligibilityReason.ResourceTypeNotEligible);
        }

        // Everything else must be unmoved by the flag.
        foreach (DeviceKind kind in new[]
                 {
                     DeviceKind.Battery, DeviceKind.EvCharger, DeviceKind.SolarPv,
                     DeviceKind.BaseLoad, DeviceKind.Unspecified,
                 })
        {
            FacilityEligibility.Evaluate(Facility(kind), on).IsEligible
                .ShouldBe(
                    FacilityEligibility.Evaluate(Facility(kind), off).IsEligible,
                    $"the thermostat flag must not change eligibility for {kind}");
        }
    }

    /// <summary>
    /// The other open interpretation 2.0 names: whether standalone solar counts. Same shape, same
    /// isolation requirement.
    /// </summary>
    [Fact]
    public void Standalone_solar_flag_moves_solar_and_nothing_else()
    {
        RulesProfile on = RulesProfile.RtoBaaja2108 with { StandaloneSolarIsEligible = true };
        RulesProfile off = RulesProfile.RtoBaaja2108 with { StandaloneSolarIsEligible = false };

        FacilityEligibility.Evaluate(Facility(DeviceKind.SolarPv), on).IsEligible.ShouldBeTrue();
        FacilityEligibility.Evaluate(Facility(DeviceKind.SolarPv), off).IsEligible.ShouldBeFalse();

        foreach (DeviceKind kind in new[]
                 {
                     DeviceKind.Battery, DeviceKind.EvCharger, DeviceKind.HeatPump,
                     DeviceKind.WaterHeater, DeviceKind.BaseLoad,
                 })
        {
            FacilityEligibility.Evaluate(Facility(kind), on).IsEligible
                .ShouldBe(
                    FacilityEligibility.Evaluate(Facility(kind), off).IsEligible,
                    $"the solar flag must not change eligibility for {kind}");
        }
    }

    /// <summary>
    /// Decision 0052: the enacted "deliver electricity within 15 minutes" test, under both readings.
    /// A facility that can give <i>some</i> reduction but not its full rating is the discriminating
    /// case - it qualifies under the permissive reading the owner chose and fails under the strict
    /// one.
    /// </summary>
    [Theory]
    [InlineData(DeliveryTest.AnyDispatchableReduction, 2.0, true)]
    [InlineData(DeliveryTest.FullRatedCapacity, 2.0, false)]
    [InlineData(DeliveryTest.AnyDispatchableReduction, 7.0, true)]
    [InlineData(DeliveryTest.FullRatedCapacity, 7.0, true)]
    [InlineData(DeliveryTest.AnyDispatchableReduction, 0.0, false)]
    [InlineData(DeliveryTest.FullRatedCapacity, 0.0, false)]
    public void Delivery_test_readings(DeliveryTest test, double deliverableKw, bool expected)
    {
        RulesProfile profile = RulesProfile.RtoBaaja2108 with { DeliveryTest = test };

        EligibilityResult result = FacilityEligibility.Evaluate(
            Facility(DeviceKind.WaterHeater, deliverableKw), profile);

        result.IsEligible.ShouldBe(
            expected, $"{test} with {deliverableKw} kW deliverable against a 7 kW rating");
    }

    /// <summary>
    /// The shipped profile uses the permissive reading, per the owner's decision in 0052. Asserted
    /// explicitly so a later edit to the default is a deliberate act with a failing test, not a
    /// silent change to every study's eligible capacity.
    /// </summary>
    [Fact]
    public void The_shipped_profile_uses_the_permissive_reading()
    {
        RulesProfile.RtoBaaja2108.DeliveryTest.ShouldBe(DeliveryTest.AnyDispatchableReduction);
    }

    /// <summary>
    /// Decision 0052's consequence: a stale facility is never counted as deliverable. Under the
    /// permissive reading the test is "can it give something", and a stale snapshot's deliverable
    /// figure is a memory rather than a measurement - so a device that went dark mid-event must not
    /// keep its eligibility on the strength of its last good reading.
    /// </summary>
    [Fact]
    public void A_stale_facility_is_never_deliverable_under_either_reading()
    {
        foreach (DeliveryTest test in Enum.GetValues<DeliveryTest>())
        {
            RulesProfile profile = RulesProfile.RtoBaaja2108 with { DeliveryTest = test };
            FacilitySnapshot stale = Facility(DeviceKind.Battery) with { ReadingIsFresh = false };

            EligibilityResult result = FacilityEligibility.Evaluate(stale, profile);

            result.IsEligible.ShouldBeFalse($"a stale facility must not qualify under {test}");
            result.Reasons.ShouldContain(EligibilityReason.ReadingIsStale);

            // And the reason must be staleness, not a deliverability verdict the VPP cannot support.
            result.Reasons.ShouldNotContain(EligibilityReason.NothingDeliverableRightNow);
            result.Reasons.ShouldNotContain(EligibilityReason.CannotDeliverFullRating);
        }
    }

    /// <summary>
    /// Decision 0052's reason-code requirement: "ineligible by rating" and "ineligible by
    /// deliverability right now" must be distinguishable, because the first is permanent for that
    /// device and the second describes only this instant. A dashboard that collapsed them would
    /// show devices flickering with no explanation.
    /// </summary>
    [Fact]
    public void Rating_and_deliverability_failures_are_distinguishable()
    {
        EligibilityResult byRating = FacilityEligibility.Evaluate(
            Facility(DeviceKind.Battery) with { RatedKw = 1.0, DeliverableKw = 1.0 },
            RulesProfile.RtoBaaja2108);

        EligibilityResult byDeliverability = FacilityEligibility.Evaluate(
            Facility(DeviceKind.Battery, deliverableKw: 0.0), RulesProfile.RtoBaaja2108);

        byRating.Reasons.ShouldContain(EligibilityReason.BelowMinimumRating);
        byRating.Reasons.ShouldNotContain(EligibilityReason.NothingDeliverableRightNow);

        byDeliverability.Reasons.ShouldContain(EligibilityReason.NothingDeliverableRightNow);
        byDeliverability.Reasons.ShouldNotContain(EligibilityReason.BelowMinimumRating);
    }
}
