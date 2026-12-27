using Contracts.V1;

namespace Vpp.Bidding;

/// <summary>
/// PLAN-phase2.md 3.5: "commit the season's P90 availability during stress hours, minus a safety
/// margin (config)."
/// </summary>
public static class CapacityBidder
{
    /// <summary>
    /// Bids <paramref name="p90Kw"/> reduced by <paramref name="safetyMarginFraction"/>, at
    /// $0.00: the VPP has no marginal cost to stand by, so any nonnegative clearing price is
    /// worth accepting - this is "rule-based first" (3.5) in its simplest form, a price-taker
    /// rather than a reservation price nothing here has grounds to set higher. Returns
    /// <c>null</c>, not a zero-quantity bid, when <paramref name="circuitConstrained"/> - decision
    /// 0059's "reduced to zero" stance for a constrained circuit, extended to bidding: there is
    /// nothing to bid at all, not a bid for zero.
    /// </summary>
    public static Bid? Bid(
        ulong bidId, long seasonStartSeconds, uint seasonDurationSeconds,
        float p90Kw, float safetyMarginFraction, bool circuitConstrained)
    {
        BidGuard.Nonnegative(p90Kw, nameof(p90Kw));
        BidGuard.Fraction(safetyMarginFraction, nameof(safetyMarginFraction));

        if (circuitConstrained)
        {
            return null;
        }

        return new Bid
        {
            BidId = bidId,
            Product = MarketProduct.Capacity,
            IntervalStartSeconds = seasonStartSeconds,
            IntervalDurationSeconds = seasonDurationSeconds,
            QuantityKw = p90Kw * (1f - safetyMarginFraction),
            LimitPriceUsd = "0.00",
        };
    }
}
