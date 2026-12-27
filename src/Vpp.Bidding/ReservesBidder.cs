using Contracts.V1;

namespace Vpp.Bidding;

/// <summary>PLAN-phase2.md 3.5: "offer remaining P90 headroom in hours not committed elsewhere."</summary>
public static class ReservesBidder
{
    /// <summary>
    /// Bids whatever of <paramref name="p90Kw"/> is not already claimed by
    /// <paramref name="alreadyCommittedKw"/> (capacity, or anything else the caller has already
    /// bid this hour into), reduced by <paramref name="safetyMarginFraction"/>, at $0.00 - the
    /// same price-taker reasoning as <see cref="CapacityBidder"/>. Returns <c>null</c>, not a
    /// zero-quantity bid, when <paramref name="circuitConstrained"/> or when nothing is left to
    /// offer.
    /// </summary>
    public static Bid? Bid(
        ulong bidId, long hourStartSeconds, float p90Kw, float alreadyCommittedKw,
        float safetyMarginFraction, bool circuitConstrained)
    {
        BidGuard.Nonnegative(p90Kw, nameof(p90Kw));
        BidGuard.Nonnegative(alreadyCommittedKw, nameof(alreadyCommittedKw));
        BidGuard.Fraction(safetyMarginFraction, nameof(safetyMarginFraction));

        if (circuitConstrained)
        {
            return null;
        }

        float headroomKw = Math.Max(0f, p90Kw - alreadyCommittedKw) * (1f - safetyMarginFraction);
        if (headroomKw <= 0f)
        {
            return null;
        }

        return new Bid
        {
            BidId = bidId,
            Product = MarketProduct.Reserves,
            IntervalStartSeconds = hourStartSeconds,
            IntervalDurationSeconds = 3600,
            QuantityKw = headroomKw,
            LimitPriceUsd = "0.00",
        };
    }
}
