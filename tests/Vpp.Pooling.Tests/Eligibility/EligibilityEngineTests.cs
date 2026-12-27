using Contracts.V1;
using Shouldly;
using Vpp.Eligibility;
using Vpp.Fleet;
using Vpp.Rules;
using Xunit;

namespace Vpp.Eligibility.Tests;

/// <summary>
/// <c>PLAN-phase2.md</c> 2.4's <c>Regulatory</c> tests: "every rule exercised through the engine,
/// not just the config," "eligibility is a pure function of (state, freshness, profile)," and
/// "staleness loses and regains eligibility at the configured point."
/// </summary>
[Trait("Category", "Regulatory")]
public sealed class EligibilityEngineTests
{
    private const uint DeviceId = 1;
    private static readonly float Horizon = DecayPolicy.HorizonSeconds(DeviceKind.Battery);

    private static (EligibilityEngine Engine, DeviceRegistry Registry, FleetState Fleet) Build(
        DeviceInfo device)
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { device } });
        FleetState fleet = new(registry);
        return (new EligibilityEngine(registry, fleet), registry, fleet);
    }

    private static DeviceInfo QualifyingBattery() => new()
    {
        DeviceId = DeviceId,
        Kind = DeviceKind.Battery,
        Enrolled = true,
        MaxChargeKw = 10f,
        MaxDischargeKw = 10f,
    };

    [Fact]
    public void A_device_never_reported_has_no_answer()
    {
        (EligibilityEngine engine, _, _) = Build(QualifyingBattery());

        engine.Evaluate(DeviceId, nowSimTimeSeconds: 0, RulesProfile.RtoBaaja2108).ShouldBeNull();
        engine.EvaluateAll(nowSimTimeSeconds: 0, RulesProfile.RtoBaaja2108).ShouldBeEmpty();
    }

    /// <summary>
    /// Decision 0054's decay horizon is the "configured point": confidence is strictly positive
    /// one second before it, exactly zero at it, and restored the instant a fresh reading arrives
    /// - exercised here through the engine end to end rather than against a hand-built snapshot.
    /// </summary>
    [Fact]
    public void Staleness_loses_eligibility_at_the_horizon_and_regains_it_on_a_fresh_reading()
    {
        (EligibilityEngine engine, _, FleetState fleet) = Build(QualifyingBattery());
        fleet.Record(new DeviceReading { DeviceId = DeviceId, SimTimeSeconds = 0, PowerKw = -10f });

        long justBeforeHorizon = (long)Horizon - 1;
        EligibilityResult beforeHorizon = engine.Evaluate(
            DeviceId, justBeforeHorizon, RulesProfile.RtoBaaja2108)!.Value;
        beforeHorizon.IsEligible.ShouldBeTrue(beforeHorizon.Reasons.ToString());

        long atHorizon = (long)Horizon;
        EligibilityResult atHorizonResult = engine.Evaluate(
            DeviceId, atHorizon, RulesProfile.RtoBaaja2108)!.Value;
        atHorizonResult.IsEligible.ShouldBeFalse();
        atHorizonResult.Reasons.ShouldContain(EligibilityReason.ReadingIsStale);

        // Well past the horizon, still stale - confidence stays clamped at zero rather than going
        // negative or wrapping.
        EligibilityResult longAfter = engine.Evaluate(
            DeviceId, atHorizon + 10_000, RulesProfile.RtoBaaja2108)!.Value;
        longAfter.IsEligible.ShouldBeFalse();
        longAfter.Reasons.ShouldContain(EligibilityReason.ReadingIsStale);

        // A fresh reading at the stale sim time restores eligibility immediately - nothing about
        // staleness is sticky once new evidence arrives.
        fleet.Record(new DeviceReading { DeviceId = DeviceId, SimTimeSeconds = atHorizon, PowerKw = -10f });
        EligibilityResult regained = engine.Evaluate(
            DeviceId, atHorizon, RulesProfile.RtoBaaja2108)!.Value;
        regained.IsEligible.ShouldBeTrue(regained.Reasons.ToString());
    }

    /// <summary>
    /// Same (device, sim time, profile) answered twice must answer the same way: nothing is
    /// cached or mutated by asking, so the engine cannot drift between two calls over the same
    /// state.
    /// </summary>
    [Fact]
    public void Evaluating_the_same_state_twice_produces_the_same_result()
    {
        (EligibilityEngine engine, _, FleetState fleet) = Build(QualifyingBattery());
        fleet.Record(new DeviceReading { DeviceId = DeviceId, SimTimeSeconds = 0, PowerKw = -10f });

        EligibilityResult first = engine.Evaluate(DeviceId, 100, RulesProfile.RtoBaaja2108)!.Value;
        EligibilityResult second = engine.Evaluate(DeviceId, 100, RulesProfile.RtoBaaja2108)!.Value;

        second.IsEligible.ShouldBe(first.IsEligible);
        second.Reasons.ShouldBe(first.Reasons);
    }

    /// <summary>
    /// <c>PLAN-phase2.md</c> 2.4: "every ineligible device has a reason code" - asserted across a
    /// deliberately mixed fleet, through <see cref="EligibilityEngine.EvaluateAll"/> rather than
    /// against hand-built snapshots (that pure-function guarantee is <c>Vpp.Rules.Tests</c>'s own
    /// job; this is the engine wiring it up correctly).
    /// </summary>
    [Fact]
    public void Every_ineligible_device_in_a_mixed_fleet_carries_a_reason_through_the_engine()
    {
        DeviceInfo eligibleBattery = QualifyingBattery();
        DeviceInfo tooSmall = new()
        {
            DeviceId = 2,
            Kind = DeviceKind.Battery,
            Enrolled = true,
            MaxChargeKw = 1f,
            MaxDischargeKw = 1f,
        };
        DeviceInfo unenrolled = new()
        {
            DeviceId = 3,
            Kind = DeviceKind.Battery,
            Enrolled = false,
            MaxChargeKw = 10f,
            MaxDischargeKw = 10f,
        };
        DeviceInfo notDispatchable = new()
        {
            DeviceId = 4,
            Kind = DeviceKind.EvCharger,
            Enrolled = true,
            MaxChargeKw = 10f,
            MaxDischargeKw = 10f,
        };

        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Devices = { eligibleBattery, tooSmall, unenrolled, notDispatchable },
        });
        FleetState fleet = new(registry);
        foreach (DeviceInfo device in new[] { eligibleBattery, tooSmall, unenrolled, notDispatchable })
        {
            fleet.Record(new DeviceReading { DeviceId = device.DeviceId, SimTimeSeconds = 0, PowerKw = -10f });
        }

        EligibilityEngine engine = new(registry, fleet);
        IReadOnlyList<EligibilityResult> results = engine.EvaluateAll(0, RulesProfile.RtoBaaja2108);

        results.Count.ShouldBe(4);
        foreach (EligibilityResult result in results)
        {
            result.Reasons.ShouldNotBeEmpty($"device {result.DeviceId} must say why");

            if (!result.IsEligible)
            {
                result.Reasons.ShouldNotContain(EligibilityReason.Eligible);
            }
        }

        results.Single(r => r.DeviceId == eligibleBattery.DeviceId).IsEligible.ShouldBeTrue();
        results.Single(r => r.DeviceId == tooSmall.DeviceId).Reasons
            .ShouldContain(EligibilityReason.BelowMinimumRating);
        results.Single(r => r.DeviceId == unenrolled.DeviceId).Reasons
            .ShouldContain(EligibilityReason.NotEnrolled);
        results.Single(r => r.DeviceId == notDispatchable.DeviceId).Reasons
            .ShouldContain(EligibilityReason.NotDispatchableOnSignal);
    }
}
