using Shouldly;
using Vpp.Rules;
using Xunit;

namespace Vpp.Rules.Tests;

/// <summary>
/// <c>PLAN-phase2.md</c> 2.0's market-access clauses, and the profile-loading rules.
/// </summary>
[Trait("Category", "Regulatory")]
public sealed class MarketRuleTests
{
    /// <summary>
    /// Section 2108, markets: "energy, capacity, or ancillary services markets". All three open
    /// under the counterfactual profile, none under Spokane as it is - which is the comparison the
    /// whole project rests on.
    /// </summary>
    [Theory]
    [InlineData(MarketProduct.Energy)]
    [InlineData(MarketProduct.Capacity)]
    [InlineData(MarketProduct.AncillaryServices)]
    public void All_three_products_are_open_under_market_access(MarketProduct product)
    {
        MarketParticipationRules.IsProductOpen(product, RulesProfile.RtoBaaja2108).ShouldBeTrue();
        MarketParticipationRules.IsProductOpen(product, RulesProfile.SpokaneToday).ShouldBeFalse();
    }

    /// <summary>
    /// Section 2108: participation in the energy market may not be a precondition to participation
    /// in the capacity market. <c>PLAN-phase2.md</c> 3.3 names this as a <c>Regulatory</c> test.
    /// </summary>
    [Theory]
    [InlineData(false, true, "capacity without energy must be permitted under the enacted bar")]
    [InlineData(true, true, "capacity with energy is permitted either way")]
    public void Capacity_participation_is_not_conditioned_on_energy(
        bool participatesInEnergy, bool expected, string rule)
    {
        MarketParticipationRules
            .MayParticipateInCapacity(RulesProfile.RtoBaaja2108, participatesInEnergy)
            .ShouldBe(expected, rule);
    }

    /// <summary>
    /// The bar has teeth only if the permissive configuration actually differs. A profile that
    /// allowed conditioning must refuse capacity-without-energy - otherwise the field is decorative
    /// and the test above proves nothing.
    /// </summary>
    [Fact]
    public void The_conditioning_bar_is_not_decorative()
    {
        RulesProfile permissive = RulesProfile.RtoBaaja2108 with
        {
            CapacityMayRequireEnergyParticipation = true,
        };

        MarketParticipationRules.MayParticipateInCapacity(permissive, participatesInEnergy: false)
            .ShouldBeFalse("a profile that permits conditioning must bar capacity-only participation");
        MarketParticipationRules.MayParticipateInCapacity(permissive, participatesInEnergy: true)
            .ShouldBeTrue();
    }

    /// <summary>
    /// Section 2108, double compensation: no payment from both a wholesale market and a state
    /// program "for the same service in the same time interval". <b>Both halves matter.</b>
    /// </summary>
    [Theory]
    [InlineData(MarketProduct.Energy, 0L, MarketProduct.Energy, 0L, true, "same service, same interval")]
    [InlineData(MarketProduct.Energy, 0L, MarketProduct.Energy, 3600L, false, "same service, different interval")]
    [InlineData(MarketProduct.Capacity, 0L, MarketProduct.Energy, 0L, false, "different service, same interval")]
    [InlineData(MarketProduct.AncillaryServices, 0L, MarketProduct.Energy, 0L, false, "different service, same interval")]
    public void Double_compensation_requires_same_service_and_same_interval(
        MarketProduct wholesaleProduct,
        long wholesaleStart,
        MarketProduct stateProduct,
        long stateStart,
        bool expected,
        string rule)
    {
        bool prohibited = MarketParticipationRules.IsProhibitedDoubleCompensation(
            RulesProfile.RtoBaaja2108,
            new ServiceInterval(wholesaleProduct, wholesaleStart),
            new ServiceInterval(stateProduct, stateStart));

        prohibited.ShouldBe(expected, rule);
    }

    /// <summary>
    /// The bill's own example, which <c>PLAN-phase2.md</c> 3.7 makes a required <c>Regulatory</c>
    /// test: a battery credited at retail for energy can still earn wholesale capacity and
    /// ancillary revenue, but not wholesale energy revenue, for the same interval.
    /// </summary>
    [Fact]
    public void A_retail_credited_battery_keeps_capacity_and_ancillary_revenue()
    {
        const long Interval = 1_800L;
        ServiceInterval retailEnergy = new(MarketProduct.Energy, Interval);

        MarketParticipationRules.IsProhibitedDoubleCompensation(
                RulesProfile.RtoBaaja2108, new ServiceInterval(MarketProduct.Energy, Interval), retailEnergy)
            .ShouldBeTrue("wholesale energy stacked on a retail energy credit is the prohibited case");

        MarketParticipationRules.IsProhibitedDoubleCompensation(
                RulesProfile.RtoBaaja2108, new ServiceInterval(MarketProduct.Capacity, Interval), retailEnergy)
            .ShouldBeFalse("capacity is a different service");

        MarketParticipationRules.IsProhibitedDoubleCompensation(
                RulesProfile.RtoBaaja2108, new ServiceInterval(MarketProduct.AncillaryServices, Interval), retailEnergy)
            .ShouldBeFalse("ancillary services are a different service");
    }

    /// <summary>
    /// Section 2108, utility duties: a distribution utility may deny dispatch only where
    /// "reasonably necessary for safety and reliability". <c>PLAN-phase2.md</c> 2.7 logs every veto
    /// so this can be checked after the fact.
    /// </summary>
    [Theory]
    [InlineData(UtilityVetoReason.Safety, true)]
    [InlineData(UtilityVetoReason.Reliability, true)]
    [InlineData(UtilityVetoReason.Commercial, false)]
    [InlineData(UtilityVetoReason.Other, false)]
    public void Utility_vetoes_are_limited_to_safety_and_reliability(
        UtilityVetoReason reason, bool expected)
    {
        MarketParticipationRules.IsPermittedUtilityVeto(RulesProfile.RtoBaaja2108, reason)
            .ShouldBe(expected, $"veto ground: {reason}");
    }

    /// <summary>
    /// <b>Section 2108 imposes no interconnection deadline</b>, so neither shipped profile models
    /// one. The section's duty is qualitative - it bars a utility from blocking or unreasonably
    /// conditioning participation - and interconnection timing is left to state law and state
    /// regulation. This test pins the <i>absence</i> of a federal deadline, which is the part a
    /// future edit is most likely to get wrong by "restoring" a plausible number.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(400)]
    [InlineData(100_000)]
    public void Neither_profile_models_a_federal_interconnection_deadline(int daysWaiting)
    {
        foreach (RulesProfile profile in RulesProfile.All)
        {
            profile.InterconnectionDeadlineDays.ShouldBeNull(
                $"{profile.Name} must not assert a deadline Section 2108 does not impose");

            MarketParticipationRules.MayRefuseInterconnection(profile, daysWaiting)
                .ShouldBeTrue($"{profile.Name} models no interconnection deadline");
        }
    }

    /// <summary>
    /// The field still works, because a Washington-specific study may want a WUTC-derived timeline.
    /// Anything set there is a <b>state-regulation assumption</b>, never Section 2108.
    /// </summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(29, true)]
    [InlineData(30, false)]
    [InlineData(400, false)]
    public void A_state_derived_deadline_can_be_modelled_when_one_is_set(int daysWaiting, bool mayRefuse)
    {
        RulesProfile stateRule = RulesProfile.RtoBaaja2108 with { InterconnectionDeadlineDays = 30 };

        MarketParticipationRules.MayRefuseInterconnection(stateRule, daysWaiting)
            .ShouldBe(mayRefuse, $"a modelled 30-day state deadline at {daysWaiting} days");
    }

    /// <summary>
    /// Section 2108, utility duties: allow exports. A battery confined to self-consumption keeps its
    /// nameplate and loses most of its wholesale energy value, so this one quietly guts the
    /// counterfactual if it is wrong rather than failing loudly.
    /// </summary>
    [Fact]
    public void Exports_must_be_allowed_under_market_access()
    {
        MarketParticipationRules.MayRefuseExport(RulesProfile.RtoBaaja2108)
            .ShouldBeFalse("the enacted text requires utilities to allow exports");
        MarketParticipationRules.MayRefuseExport(RulesProfile.SpokaneToday)
            .ShouldBeTrue("Spokane as it is imposes no export duty");
    }

    /// <summary>
    /// Section 2108, utility duties: accept market telemetry. The enacted text bars metering
    /// requirements "beyond the statutory definitions", so the duty protects a facility that meets
    /// the definition - and only such a facility.
    /// </summary>
    [Theory]
    [InlineData(true, false, "a facility meeting the definition cannot be refused")]
    [InlineData(false, true, "one that does not is refused for the definition, not for extra requirements")]
    public void Market_telemetry_must_be_accepted_when_it_meets_the_definition(
        bool meetsStatutoryMetering, bool mayRefuse, string rule)
    {
        MarketParticipationRules
            .MayRefuseMarketTelemetry(RulesProfile.RtoBaaja2108, meetsStatutoryMetering)
            .ShouldBe(mayRefuse, rule);

        MarketParticipationRules
            .MayRefuseMarketTelemetry(RulesProfile.SpokaneToday, meetsStatutoryMetering)
            .ShouldBeTrue("Spokane as it is imposes no telemetry-acceptance duty");
    }

    /// <summary>
    /// Decision 0052, recorded as an assumption: market access is modelled as available throughout
    /// the study period by default, so the headline studies of June 2021 and January 2024 are not
    /// zeroed by an effective date in 2028. Setting the date restores the real phase-in.
    /// </summary>
    [Fact]
    public void Market_access_is_available_throughout_unless_a_date_is_set()
    {
        DateOnly heatDome = new(2021, 6, 28);
        DateOnly coldSnap = new(2024, 1, 13);

        MarketParticipationRules.IsMarketAccessInEffect(RulesProfile.RtoBaaja2108, heatDome)
            .ShouldBeTrue("the June 2021 study must not be zeroed by a 2028 effective date");
        MarketParticipationRules.IsMarketAccessInEffect(RulesProfile.RtoBaaja2108, coldSnap)
            .ShouldBeTrue("the January 2024 study must not be zeroed either");

        RulesProfile phasedIn = RulesProfile.RtoBaaja2108 with
        {
            MarketAccessEffectiveDate = new DateOnly(2028, 6, 3),
        };

        MarketParticipationRules.IsMarketAccessInEffect(phasedIn, heatDome).ShouldBeFalse();
        MarketParticipationRules.IsMarketAccessInEffect(phasedIn, new DateOnly(2028, 6, 2)).ShouldBeFalse();
        MarketParticipationRules.IsMarketAccessInEffect(phasedIn, new DateOnly(2028, 6, 3)).ShouldBeTrue();

        // And no date revives access under a profile that has none at all.
        MarketParticipationRules.IsMarketAccessInEffect(RulesProfile.SpokaneToday, heatDome).ShouldBeFalse();
    }
}

/// <summary>
/// <c>PLAN-phase2.md</c> 2.0: "profiles load and validate; an invalid profile fails with a clear
/// error."
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProfileValidationTests
{
    /// <summary>Both shipped profiles are self-consistent.</summary>
    [Fact]
    public void Shipped_profiles_validate()
    {
        foreach (RulesProfile profile in RulesProfile.All)
        {
            Should.NotThrow(profile.Validate, $"{profile.Name} must be self-consistent");
        }
    }

    /// <summary>
    /// The shipped profiles encode the <b>enacted</b> thresholds. Pinned explicitly because
    /// decision 0052 exists to stop the draft's numbers being used, and a silently reverted
    /// constant is exactly the regression that record guards against.
    /// </summary>
    [Fact]
    public void The_counterfactual_profile_encodes_the_enacted_thresholds()
    {
        RulesProfile profile = RulesProfile.RtoBaaja2108;

        profile.MinimumFacilityKw.ShouldBe(5.0);
        profile.MaximumFacilityKw.ShouldBe(5_000.0, "the enacted text added a 5 MW ceiling");
        profile.MinimumAggregationFacilities.ShouldBe(2);
        profile.MinimumAggregationKw.ShouldBe(100.0);
        profile.DeliveryDeadlineSeconds.ShouldBe(900);
        profile.CapacityMayRequireEnergyParticipation.ShouldBeFalse();
        profile.DoubleCompensationAllowed.ShouldBeFalse();
        profile.UtilityMayBlockBeyondSafetyAndReliability.ShouldBeFalse();
        profile.MustAllowExports.ShouldBeTrue();
        profile.MustAcceptMarketTelemetry.ShouldBeTrue();
        profile.InterconnectionDeadlineDays.ShouldBeNull("Section 2108 imposes no interconnection deadline");
    }

    /// <summary>Each invalid profile fails, and the message names what is wrong.</summary>
    [Theory]
    [InlineData("name", "needs a name")]
    [InlineData("version", "version must be positive")]
    [InlineData("inverted-bounds", "must exceed the minimum")]
    [InlineData("negative-minimum", "cannot be negative")]
    [InlineData("zero-facilities", "at least one facility")]
    [InlineData("zero-deadline", "deadline must be positive")]
    [InlineData("incoherent-double-compensation", "cannot occur")]
    [InlineData("zero-interconnection-deadline", "not a deadline")]
    [InlineData("access-without-exports", "not permitted to deliver")]
    public void Invalid_profiles_fail_with_a_clear_error(string mutation, string expectedFragment)
    {
        RulesProfile profile = mutation switch
        {
            "name" => RulesProfile.RtoBaaja2108 with { Name = "  " },
            "version" => RulesProfile.RtoBaaja2108 with { Version = 0 },
            "inverted-bounds" => RulesProfile.RtoBaaja2108 with { MaximumFacilityKw = 1.0 },
            "negative-minimum" => RulesProfile.RtoBaaja2108 with { MinimumFacilityKw = -1.0 },
            "zero-facilities" => RulesProfile.RtoBaaja2108 with { MinimumAggregationFacilities = 0 },
            "zero-deadline" => RulesProfile.RtoBaaja2108 with { DeliveryDeadlineSeconds = 0 },
            "incoherent-double-compensation" => RulesProfile.SpokaneToday with
            {
                DoubleCompensationAllowed = true,
            },
            "zero-interconnection-deadline" => RulesProfile.RtoBaaja2108 with
            {
                InterconnectionDeadlineDays = 0,
            },
            "access-without-exports" => RulesProfile.RtoBaaja2108 with { MustAllowExports = false },
            _ => throw new InvalidOperationException($"No mutation named {mutation}"),
        };

        InvalidOperationException error = Should.Throw<InvalidOperationException>(profile.Validate);
        error.Message.ShouldContain(expectedFragment);
    }
}
