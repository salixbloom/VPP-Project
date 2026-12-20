using Contracts.V1;
using Shouldly;
using Vpp.Bidding;
using Xunit;

namespace Vpp.Bidding.Tests;

[Trait("Category", "Unit")]
public sealed class CapacityBidderTests
{
    [Fact]
    public void Bids_P90_reduced_by_the_safety_margin()
    {
        Bid? bid = CapacityBidder.Bid(1, 0, 31_536_000, p90Kw: 100f, safetyMarginFraction: 0.1f, circuitConstrained: false);

        bid.ShouldNotBeNull();
        bid.Product.ShouldBe(MarketProduct.Capacity);
        bid.QuantityKw.ShouldBe(90f);
        bid.LimitPriceUsd.ShouldBe("0.00");
    }

    [Fact]
    public void A_zero_safety_margin_bids_the_full_P90()
    {
        Bid? bid = CapacityBidder.Bid(1, 0, 31_536_000, 100f, 0f, false);

        bid!.QuantityKw.ShouldBe(100f);
    }

    [Fact]
    public void A_constrained_circuit_produces_no_bid_at_all()
    {
        Bid? bid = CapacityBidder.Bid(1, 0, 31_536_000, 100f, 0f, circuitConstrained: true);

        bid.ShouldBeNull();
    }

    [Fact]
    public void A_higher_safety_margin_never_increases_the_bid()
    {
        Bid? smallerMargin = CapacityBidder.Bid(1, 0, 31_536_000, 100f, 0.1f, false);
        Bid? largerMargin = CapacityBidder.Bid(1, 0, 31_536_000, 100f, 0.5f, false);

        largerMargin!.QuantityKw.ShouldBeLessThanOrEqualTo(smallerMargin!.QuantityKw);
    }

    [Fact]
    public void A_negative_P90_is_rejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => CapacityBidder.Bid(1, 0, 1, -1f, 0f, false));
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(1.0f)]
    public void An_out_of_range_margin_is_rejected(float margin)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => CapacityBidder.Bid(1, 0, 1, 100f, margin, false));
    }
}
