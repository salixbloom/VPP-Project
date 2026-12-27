using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Vpp.Rules;
using Xunit;

namespace Vpp.Eligibility.Tests;

/// <summary>
/// PLAN-phase2.md 3.3: "switching profiles on the same seed changes only the market layer: sim
/// physics up to the first dispatch is identical." <c>Architecture.Tests</c>'
/// <c>Sim_never_depends_on_vpp_market_or_dashboard</c> is what actually makes this true - <c>Sim.*</c>
/// cannot see <see cref="RulesProfile"/> at all, so no simulated physics can possibly depend on
/// which one is active. What is left to demonstrate here is the other half: feeding the exact
/// same <see cref="DeviceRegistry"/>/<see cref="FleetState"/> - the same object instances, not
/// merely equal values - into <see cref="EligibilityEngine"/> under each profile does produce a
/// different answer, so the two profiles are not simply identical in practice too. The first
/// point of divergence is eligibility, and nothing upstream of it ever runs twice.
/// </summary>
[Trait("Category", "Regulatory")]
public sealed class ProfileIsolationTests
{
    private const uint DeviceId = 1;

    [Fact]
    public void The_same_fleet_state_diverges_only_at_eligibility_between_the_two_profiles()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Devices =
            {
                new DeviceInfo
                {
                    DeviceId = DeviceId,
                    Kind = DeviceKind.Battery,
                    Enrolled = true,
                    MaxChargeKw = 10f,
                    MaxDischargeKw = 10f,
                },
            },
        });
        FleetState fleet = new(registry);
        fleet.Seed(DeviceId, simTimeSeconds: 0, powerKw: 1f, stateOfChargeFraction: 0.8f, temperatureC: 20f);
        EligibilityEngine engine = new(registry, fleet);

        // Literally the same registry and fleet objects feed both calls - there is no way for
        // anything "upstream" to have changed between them.
        EligibilityResult underSpokaneToday = engine.Evaluate(DeviceId, 0, RulesProfile.SpokaneToday)!.Value;
        EligibilityResult underRtoBaaja = engine.Evaluate(DeviceId, 0, RulesProfile.RtoBaaja2108)!.Value;

        underSpokaneToday.DeviceId.ShouldBe(underRtoBaaja.DeviceId, "the facility evaluated did not change");
        underSpokaneToday.IsEligible.ShouldBeFalse("SpokaneToday grants no wholesale market access at all");
        underSpokaneToday.Reasons.ShouldContain(EligibilityReason.NoWholesaleMarketAccess);
        underRtoBaaja.IsEligible.ShouldBeTrue("the identical device and reading are eligible once market access exists");
    }
}
