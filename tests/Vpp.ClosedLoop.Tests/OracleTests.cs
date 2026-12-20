using Contracts.V1;
using Shouldly;
using Sim.Core.Devices;
using Vpp.Settlement;
using Xunit;

namespace Vpp.ClosedLoop.Tests;

/// <summary>
/// PLAN-phase2.md 3.7: "energy and capacity settled match what the sim actually delivered." A
/// real <see cref="Battery"/> step - the same physics <c>Sim.Core</c> runs for real, not a
/// hand-typed "measured" number - produces the ground truth; the settlement math is checked
/// against whatever that ground truth actually was, the same comparison style decision 0059's
/// <c>UtilityConstraintOracleTests</c> established for a real <c>Sim.Grid.GridMonitor</c>.
/// </summary>
[Trait("Category", "Oracle")]
public sealed class OracleTests
{
    [Fact]
    public void Energy_settlement_revenue_ties_exactly_to_what_the_battery_physics_actually_delivered()
    {
        // Commanding 10 kW discharge from a battery whose real nameplate is 5 kW - the physics
        // must clamp it, and that clamped, real figure is what settlement has to be faithful to.
        BatteryResult result = Battery.Step(
            BatterySpec.Typical, storedKwh: 10.0, BatteryMode.VppDispatch,
            homeNetKwBeforeBattery: 0f, dispatchKw: -10f, stepSeconds: 3600.0);

        float realDeliveredKw = Math.Abs(result.PowerKw);
        realDeliveredKw.ShouldBeGreaterThan(0f);
        realDeliveredKw.ShouldBeLessThanOrEqualTo(
            BatterySpec.Typical.MaxDischargeKw, "the physics must never exceed its own nameplate");

        decimal realMeasuredKwh = (decimal)realDeliveredKw; // 1-hour step: kW and kWh coincide

        Award dayAheadAward = new()
        {
            BidId = 1,
            Product = MarketProduct.DayAheadEnergy,
            IntervalStartSeconds = 0,
            IntervalDurationSeconds = 3600,
            AwardedKw = 0f, // no day-ahead position - isolates the real-time leg to realMeasuredKwh alone
            ClearingPriceUsd = "0.00",
        };

        SettlementStatement statement = Settlements.SettleEnergy(
            dayAheadAward, realTimePriceUsdPerMwh: 100m, measuredKwh: realMeasuredKwh);

        // With no day-ahead award, the whole settlement is the real-time leg on the real
        // measured energy: realMeasuredKwh / 1000 * $100/MWh.
        statement.RevenueUsd.ShouldBe(realMeasuredKwh / 1000m * 100m);
    }

    [Fact]
    public void Capacity_settlement_penalty_ties_exactly_to_what_the_battery_physics_actually_delivered_during_a_stress_event()
    {
        // A battery with less stored energy than the capacity commitment calls for cannot
        // physically deliver it - the real shortfall the physics produces is what the penalty
        // must be computed from, not an assumed number.
        BatterySpec spec = BatterySpec.Typical with { MaxDischargeKw = 20f }; // rate is not the binding limit here
        BatteryResult result = Battery.Step(
            spec, storedKwh: 5.0, BatteryMode.VppDispatch,
            homeNetKwBeforeBattery: 0f, dispatchKw: -20f, stepSeconds: 3600.0);

        float realDeliveredKw = Math.Abs(result.PowerKw);
        realDeliveredKw.ShouldBeLessThan(20f, "the energy available, not the rate, must be what binds here");

        Award capacityAward = new()
        {
            BidId = 1,
            Product = MarketProduct.Capacity,
            IntervalStartSeconds = 0,
            IntervalDurationSeconds = 86_400,
            AwardedKw = 20f,
            ClearingPriceUsd = "300.00",
        };

        SettlementStatement statement = Settlements.SettleCapacity(
            capacityAward, measuredKwDuringStress: (decimal)realDeliveredKw, penaltyUsdPerKwShortfall: 15m);

        decimal realShortfallKw = 20m - (decimal)realDeliveredKw;
        statement.PenaltyUsd.ShouldBe(realShortfallKw * 15m);
    }
}
