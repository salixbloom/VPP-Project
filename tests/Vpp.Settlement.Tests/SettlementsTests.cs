using Contracts.V1;
using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Settlement.Tests;

/// <summary>
/// PLAN-phase2.md 3.2: "settlement statements reconcile exactly with awards and measured
/// delivery" - every expected amount below is hand-computed and asserted as an exact decimal, not
/// a tolerance-based comparison, since a money mismatch of any size is the bug this category
/// exists to catch.
/// </summary>
[Trait("Category", "Financial")]
public sealed class SettlementsTests
{
    private static Award EnergyAward(float kw, string priceUsd) => new()
    {
        BidId = 1,
        Product = MarketProduct.DayAheadEnergy,
        IntervalStartSeconds = 0,
        IntervalDurationSeconds = 3600,
        AwardedKw = kw,
        ClearingPriceUsd = priceUsd,
    };

    private static Award CapacityAward(float kw, string priceUsd) => new()
    {
        BidId = 1,
        Product = MarketProduct.Capacity,
        IntervalStartSeconds = 0,
        IntervalDurationSeconds = 31_536_000, // 365 days
        AwardedKw = kw,
        ClearingPriceUsd = priceUsd,
    };

    private static Award ReservesAward(float kw, string priceUsd) => new()
    {
        BidId = 1,
        Product = MarketProduct.Reserves,
        IntervalStartSeconds = 0,
        IntervalDurationSeconds = 3600,
        AwardedKw = kw,
        ClearingPriceUsd = priceUsd,
    };

    [Fact]
    public void Energy_settles_the_day_ahead_leg_and_the_real_time_deviation_exactly()
    {
        // 10 kW for 1h at $50/MWh day-ahead = $0.50. Measured 12 kWh is 2 kWh over the
        // day-ahead commitment, settled at $80/MWh = $0.16. Total $0.66.
        Award award = EnergyAward(kw: 10f, priceUsd: "50.00");

        SettlementStatement statement = Settlements.SettleEnergy(
            award, realTimePriceUsdPerMwh: 80.00m, measuredKwh: 12m);

        statement.RevenueUsd.ShouldBe(0.66m);
        statement.PenaltyUsd.ShouldBe(0m);
        statement.NetUsd.ShouldBe(0.66m);
    }

    [Fact]
    public void Energy_settlement_rejects_a_non_day_ahead_award()
    {
        Award award = ReservesAward(10f, "1.00");

        Should.Throw<ArgumentException>(() => Settlements.SettleEnergy(award, 1m, 1m));
    }

    [Fact]
    public void Capacity_with_no_stress_event_has_no_penalty()
    {
        // 100 kW for 365 days at $300/MW-day = 0.1 MW * 365 * 300 = $10,950.
        Award award = CapacityAward(kw: 100f, priceUsd: "300.00");

        SettlementStatement statement = Settlements.SettleCapacity(
            award, measuredKwDuringStress: null, penaltyUsdPerKwShortfall: 15.00m);

        statement.RevenueUsd.ShouldBe(10_950m);
        statement.PenaltyUsd.ShouldBe(0m);
    }

    [Fact]
    public void A_stress_event_shortfall_produces_exactly_the_configured_penalty()
    {
        // Same revenue as above. Measured only 80 kW of the awarded 100 kW during the event:
        // a 20 kW shortfall at $15/kW = exactly $300.
        Award award = CapacityAward(kw: 100f, priceUsd: "300.00");

        SettlementStatement statement = Settlements.SettleCapacity(
            award, measuredKwDuringStress: 80m, penaltyUsdPerKwShortfall: 15.00m);

        statement.PenaltyUsd.ShouldBe(300m);
        statement.NetUsd.ShouldBe(10_950m - 300m);
    }

    [Fact]
    public void Over_delivering_during_a_stress_event_produces_no_negative_penalty()
    {
        Award award = CapacityAward(kw: 100f, priceUsd: "300.00");

        SettlementStatement statement = Settlements.SettleCapacity(
            award, measuredKwDuringStress: 150m, penaltyUsdPerKwShortfall: 15.00m);

        statement.PenaltyUsd.ShouldBe(0m);
    }

    [Fact]
    public void Capacity_settlement_rejects_a_non_capacity_award()
    {
        Award award = EnergyAward(10f, "1.00");

        Should.Throw<ArgumentException>(() => Settlements.SettleCapacity(award, null, 1m));
    }

    [Fact]
    public void Reserves_are_paid_for_availability_alone()
    {
        // 50 kW for 1h at $20/MWh = 0.05 MW * 1h * $20 = $1.00.
        Award award = ReservesAward(kw: 50f, priceUsd: "20.00");

        SettlementStatement statement = Settlements.SettleReserves(award);

        statement.RevenueUsd.ShouldBe(1.00m);
        statement.PenaltyUsd.ShouldBe(0m);
    }

    [Fact]
    public void Reserves_settlement_rejects_a_non_reserves_award()
    {
        Award award = EnergyAward(10f, "1.00");

        Should.Throw<ArgumentException>(() => Settlements.SettleReserves(award));
    }
}
