using System.Globalization;
using Contracts.V1;
using Vpp.Market;

namespace Vpp.Settlement;

/// <summary>
/// PLAN-phase2.md 3.2: clears bids against a price engine. A supply bid is awarded in full - its
/// own <see cref="Bid.QuantityKw"/>, never more (never less either: 3.2 does not ask for partial
/// awards, so a bid either clears entirely or not at all) - whenever its limit price is at or
/// below the interval's clearing price, the same uniform-clearing-price rule real day-ahead and
/// capacity markets use.
/// <para>
/// Real-time energy has no clearing step of its own - PLAN-phase2.md 3.2 settles it as a
/// deviation from the day-ahead award, not as a separately bid-and-cleared product - so a
/// real-time <see cref="Bid"/> here is a caller error, not a product this function skips quietly.
/// </para>
/// </summary>
public static class MarketClearing
{
    /// <summary>
    /// Clears every bid against <paramref name="prices"/>. A bid with no published price for its
    /// exact interval produces no award - there is nothing to compare its limit against, so
    /// "unrepresentable" is the honest outcome, not a guess. Awards are returned in the same order
    /// as their bids.
    /// </summary>
    public static IReadOnlyList<Award> Clear(IReadOnlyList<Bid> bids, IPriceEngine prices)
    {
        ArgumentNullException.ThrowIfNull(bids);
        ArgumentNullException.ThrowIfNull(prices);

        List<Award> awards = [];
        foreach (Bid bid in bids)
        {
            if (bid.Product == MarketProduct.RealTimeEnergy)
            {
                throw new ArgumentException(
                    "Real-time energy has no clearing step - it settles as a deviation from the day-ahead award.",
                    nameof(bids));
            }

            if (TryClearingPrice(bid, prices, out decimal clearingPrice)
                && decimal.Parse(bid.LimitPriceUsd, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) <= clearingPrice)
            {
                awards.Add(new Award
                {
                    BidId = bid.BidId,
                    Product = bid.Product,
                    IntervalStartSeconds = bid.IntervalStartSeconds,
                    IntervalDurationSeconds = bid.IntervalDurationSeconds,
                    AwardedKw = bid.QuantityKw,
                    ClearingPriceUsd = clearingPrice.ToString(CultureInfo.InvariantCulture),
                });
            }
        }

        return awards;
    }

    private static bool TryClearingPrice(Bid bid, IPriceEngine prices, out decimal clearingPrice)
    {
        PriceProduct product = ToPriceProduct(bid.Product);
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(bid.IntervalStartSeconds);
        DateTimeOffset end = start.AddSeconds(bid.IntervalDurationSeconds);

        foreach (PriceInterval interval in prices.Prices(product, start, end))
        {
            if (interval.IntervalStartUtc == start && interval.IntervalLength == end - start)
            {
                clearingPrice = interval.Price;
                return true;
            }
        }

        clearingPrice = default;
        return false;
    }

    private static PriceProduct ToPriceProduct(MarketProduct product) => product switch
    {
        MarketProduct.DayAheadEnergy => PriceProduct.DayAheadEnergy,
        MarketProduct.Capacity => PriceProduct.Capacity,
        MarketProduct.Reserves => PriceProduct.Reserves,
        _ => throw new ArgumentOutOfRangeException(nameof(product), product, "Not a biddable product."),
    };
}
