using Contracts.V1;
using Shouldly;
using Vpp.Market;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Settlement.Tests;

[Trait("Category", "Unit")]
public sealed class MarketClearingTests
{
    private static readonly DateTimeOffset HourStart = new(2024, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private static Bid DayAheadBid(ulong id, float kw, string limitPriceUsd) => new()
    {
        BidId = id,
        Product = MarketProduct.DayAheadEnergy,
        IntervalStartSeconds = HourStart.ToUnixTimeSeconds(),
        IntervalDurationSeconds = 3600,
        QuantityKw = kw,
        LimitPriceUsd = limitPriceUsd,
    };

    private static HistoricalReplay PriceOf(decimal clearingPriceUsd) => new(
    [
        new PriceInterval(PriceProduct.DayAheadEnergy, HourStart, TimeSpan.FromHours(1), clearingPriceUsd),
    ]);

    [Fact]
    public void A_bid_at_the_clearing_price_is_awarded_in_full()
    {
        Bid bid = DayAheadBid(1, kw: 10f, limitPriceUsd: "50.00");

        IReadOnlyList<Award> awards = MarketClearing.Clear([bid], PriceOf(50.00m));

        awards.Count.ShouldBe(1);
        awards[0].BidId.ShouldBe(1UL);
        awards[0].AwardedKw.ShouldBe(10f);
        awards[0].ClearingPriceUsd.ShouldBe("50.00");
    }

    [Fact]
    public void A_bid_below_the_clearing_price_is_awarded_in_full()
    {
        Bid bid = DayAheadBid(1, kw: 10f, limitPriceUsd: "40.00");

        IReadOnlyList<Award> awards = MarketClearing.Clear([bid], PriceOf(50.00m));

        awards.Count.ShouldBe(1);
        awards[0].AwardedKw.ShouldBe(10f);
    }

    [Fact]
    public void A_bid_above_the_clearing_price_is_not_awarded()
    {
        Bid bid = DayAheadBid(1, kw: 10f, limitPriceUsd: "60.00");

        IReadOnlyList<Award> awards = MarketClearing.Clear([bid], PriceOf(50.00m));

        awards.ShouldBeEmpty();
    }

    [Fact]
    public void An_award_never_exceeds_its_own_bids_quantity()
    {
        Bid bid = DayAheadBid(1, kw: 7.5f, limitPriceUsd: "10.00");

        IReadOnlyList<Award> awards = MarketClearing.Clear([bid], PriceOf(100.00m));

        awards.Single().AwardedKw.ShouldBeLessThanOrEqualTo(bid.QuantityKw);
        awards.Single().AwardedKw.ShouldBe(bid.QuantityKw);
    }

    [Fact]
    public void A_bid_with_no_published_price_for_its_exact_interval_is_not_awarded()
    {
        Bid bid = DayAheadBid(1, kw: 10f, limitPriceUsd: "1.00");
        HistoricalReplay noPrices = new([]);

        MarketClearing.Clear([bid], noPrices).ShouldBeEmpty();
    }

    [Fact]
    public void A_bid_that_only_partially_overlaps_a_priced_interval_is_not_awarded()
    {
        Bid bid = new()
        {
            BidId = 1,
            Product = MarketProduct.DayAheadEnergy,
            IntervalStartSeconds = HourStart.AddMinutes(30).ToUnixTimeSeconds(),
            IntervalDurationSeconds = 3600,
            QuantityKw = 10f,
            LimitPriceUsd = "1.00",
        };

        MarketClearing.Clear([bid], PriceOf(50.00m)).ShouldBeEmpty();
    }

    [Fact]
    public void Real_time_energy_bids_are_rejected_since_it_has_no_clearing_step()
    {
        Bid bid = DayAheadBid(1, 10f, "1.00");
        bid.Product = MarketProduct.RealTimeEnergy;

        Should.Throw<ArgumentException>(() => MarketClearing.Clear([bid], PriceOf(50.00m)));
    }

    [Fact]
    public void Capacity_and_reserves_bids_clear_the_same_way_as_day_ahead_energy()
    {
        Bid capacityBid = new()
        {
            BidId = 1,
            Product = MarketProduct.Capacity,
            IntervalStartSeconds = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
            IntervalDurationSeconds = 31_536_000,
            QuantityKw = 100f,
            LimitPriceUsd = "300.00",
        };
        HistoricalReplay capacityPrice = new(
        [
            new PriceInterval(PriceProduct.Capacity, new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
                TimeSpan.FromSeconds(31_536_000), 329.17m),
        ]);

        IReadOnlyList<Award> awards = MarketClearing.Clear([capacityBid], capacityPrice);

        awards.Single().ClearingPriceUsd.ShouldBe("329.17");
    }

    [Fact]
    public void Multiple_bids_clear_independently_in_the_same_order()
    {
        Bid accepted = DayAheadBid(1, 5f, "40.00");
        Bid rejected = DayAheadBid(2, 5f, "60.00");

        IReadOnlyList<Award> awards = MarketClearing.Clear([accepted, rejected], PriceOf(50.00m));

        awards.Single().BidId.ShouldBe(1UL);
    }
}
