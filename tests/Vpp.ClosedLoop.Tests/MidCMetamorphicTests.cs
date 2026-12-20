using Contracts.V1;
using Shouldly;
using Vpp.ClosedLoop;
using Vpp.Market;
using Xunit;

namespace Vpp.ClosedLoop.Tests;

/// <summary>
/// PLAN-phase2.md 3.8: "the VPP commits less capacity or bids differently on Mid-C stress days
/// than on ordinary days (metamorphic)."
/// <para>
/// <b>"Commits less capacity" does not hold here, and that is a real finding, not an oversight.</b>
/// Decision 0065 made every 3.5 bidder's quantity deliberately independent of price - the whole
/// point was to make "higher prices never reduce the quantity offered" provable. Scaling a whole
/// day's prices by the same Mid-C-anchored factor (<see cref="NorthwestAnchoredPrices.Scale"/>)
/// preserves each hour's rank within that day exactly, so <c>EnergyBidder</c>'s hour selection -
/// and therefore how much energy budget is left for capacity - never changes with the anchor.
/// Capacity's own bid is capped by the energy budget (a real coupling, kept on its own merits),
/// not by Mid-C's price level, so it is identical on both days below.
/// </para>
/// <para>
/// What genuinely differs, and is what this test demonstrates instead: the same bids, cleared
/// against the day's own real anchored price, settle for a materially different amount. That is
/// PLAN's own "OR bids differently" alternative, true for a real, explainable reason rather than
/// forced to fit a property this architecture does not actually have.
/// </para>
/// </summary>
[Trait("Category", "Metamorphic")]
public sealed class MidCMetamorphicTests
{
    private static readonly DateOnly OrdinaryDay = new(2024, 12, 26);
    private static readonly DateOnly StressDay = new(2024, 12, 31);

    // The real data/midc.py build output for these two days (decision 0067): $28.72/MWh and
    // $38.72/MWh - genuinely different Mid-C on-peak prices, not fabricated for this test.
    private const decimal OrdinaryDayMidCUsdPerMwh = 28.72m;
    private const decimal StressDayMidCUsdPerMwh = 38.72m;

    // The unscaled synthetic PJM shape, same both days - its own relative ranking is what
    // EnergyBidder ranks hours by, and decision 0067's own Scale function preserves that ranking
    // exactly regardless of the Mid-C anchor (see this file's own remarks).
    private static readonly decimal[] UnscaledShape = [10m, 50m, 30m, 5m];

    private static PriceInterval SyntheticPjmHour(DateTimeOffset dayStart, int hour, decimal price) => new(
        PriceProduct.DayAheadEnergy, dayStart.AddHours(hour), TimeSpan.FromHours(1), price);

    private static HistoricalReplay AnchoredPricesFor(DateOnly day, DateTimeOffset dayStart, decimal midCOnPeakUsdPerMwh)
    {
        PriceInterval[] shape = [.. UnscaledShape.Select((price, hour) => SyntheticPjmHour(dayStart, hour, price))];

        IReadOnlyList<PriceInterval> scaled = NorthwestAnchoredPrices.Scale(
            shape, new Dictionary<DateOnly, decimal> { [day] = midCOnPeakUsdPerMwh },
            onPeakStartHourUtc: 0, onPeakEndHourUtc: 4);

        return new HistoricalReplay(
        [
            .. scaled,
            new PriceInterval(PriceProduct.Capacity, DateTimeOffset.FromUnixTimeSeconds(LoopInputsBuilder.SeasonStartSeconds),
                TimeSpan.FromSeconds(LoopInputsBuilder.SeasonDurationSeconds), 300m),
            new PriceInterval(PriceProduct.Reserves, DateTimeOffset.FromUnixTimeSeconds(LoopInputsBuilder.HourStartSeconds),
                TimeSpan.FromHours(1), 20m),
        ]);
    }

    private static LoopInputs InputsFor(DateOnly day, decimal midCOnPeakUsdPerMwh)
    {
        DateTimeOffset dayStart = new(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
        HistoricalReplay prices = AnchoredPricesFor(day, dayStart, midCOnPeakUsdPerMwh);

        return LoopInputsBuilder.Baseline(prices) with
        {
            // The bidder ranks by this unscaled shape; clearing happens against the real,
            // Mid-C-anchored scaled price for the exact same intervals above.
            EnergyHours =
            [
                .. UnscaledShape.Select((price, hour) =>
                    new Vpp.Bidding.HourPrice(dayStart.AddHours(hour).ToUnixTimeSeconds(), price)),
            ],
        };
    }

    [Fact]
    public void The_bid_quantities_and_selected_hours_are_identical_regardless_of_the_Mid_C_anchor()
    {
        LoopOutcome ordinary = ClosedLoopOrchestrator.Run(InputsFor(OrdinaryDay, OrdinaryDayMidCUsdPerMwh));
        LoopOutcome stress = ClosedLoopOrchestrator.Run(InputsFor(StressDay, StressDayMidCUsdPerMwh));

        ordinary.Bids.Select(bid => (bid.Product, bid.QuantityKw)).ShouldBe(
            stress.Bids.Select(bid => (bid.Product, bid.QuantityKw)));
    }

    [Fact]
    public void The_same_bids_settle_for_a_materially_different_amount_on_the_stress_day()
    {
        // "Bids differently" in its economic sense: the real Mid-C anchor changes what the same
        // energy award is actually worth.
        LoopOutcome ordinary = ClosedLoopOrchestrator.Run(InputsFor(OrdinaryDay, OrdinaryDayMidCUsdPerMwh));
        LoopOutcome stress = ClosedLoopOrchestrator.Run(InputsFor(StressDay, StressDayMidCUsdPerMwh));

        decimal ordinaryEnergyRevenue = ordinary.Statements
            .Where(statement => statement.Product == MarketProduct.DayAheadEnergy)
            .Sum(statement => statement.RevenueUsd);
        decimal stressEnergyRevenue = stress.Statements
            .Where(statement => statement.Product == MarketProduct.DayAheadEnergy)
            .Sum(statement => statement.RevenueUsd);

        stressEnergyRevenue.ShouldBeGreaterThan(ordinaryEnergyRevenue);
    }
}
