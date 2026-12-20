using Contracts.V1;
using Shouldly;
using Vpp.Bidding;
using Xunit;

namespace Vpp.Bidding.Tests;

[Trait("Category", "Unit")]
public sealed class ReservesBidderTests
{
    [Fact]
    public void Bids_the_P90_headroom_left_after_what_is_already_committed()
    {
        Bid? bid = ReservesBidder.Bid(1, 0, p90Kw: 100f, alreadyCommittedKw: 30f, safetyMarginFraction: 0f, circuitConstrained: false);

        bid.ShouldNotBeNull();
        bid.Product.ShouldBe(MarketProduct.Reserves);
        bid.QuantityKw.ShouldBe(70f);
    }

    [Fact]
    public void Nothing_already_committed_offers_the_full_P90()
    {
        Bid? bid = ReservesBidder.Bid(1, 0, 100f, 0f, 0f, false);

        bid!.QuantityKw.ShouldBe(100f);
    }

    [Fact]
    public void Fully_committed_elsewhere_produces_no_bid_rather_than_a_zero_quantity_one()
    {
        Bid? bid = ReservesBidder.Bid(1, 0, 100f, alreadyCommittedKw: 100f, 0f, false);

        bid.ShouldBeNull();
    }

    [Fact]
    public void Committed_more_than_P90_still_produces_no_bid_rather_than_a_negative_one()
    {
        Bid? bid = ReservesBidder.Bid(1, 0, 100f, alreadyCommittedKw: 150f, 0f, false);

        bid.ShouldBeNull();
    }

    [Fact]
    public void A_constrained_circuit_produces_no_bid_at_all()
    {
        Bid? bid = ReservesBidder.Bid(1, 0, 100f, 0f, 0f, circuitConstrained: true);

        bid.ShouldBeNull();
    }

    [Fact]
    public void More_already_committed_never_increases_the_bid()
    {
        Bid? lessCommitted = ReservesBidder.Bid(1, 0, 100f, 20f, 0f, false);
        Bid? moreCommitted = ReservesBidder.Bid(1, 0, 100f, 60f, 0f, false);

        moreCommitted!.QuantityKw.ShouldBeLessThanOrEqualTo(lessCommitted!.QuantityKw);
    }
}
