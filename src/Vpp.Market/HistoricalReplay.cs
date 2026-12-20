namespace Vpp.Market;

/// <summary>
/// PLAN-phase2.md 3.1's <see cref="IPriceEngine"/> implementation: serves back exactly the
/// intervals it was built from, so "replay returns exactly the stored prices" is true by
/// construction rather than by convention - there is no interpolation or synthesis path to drift
/// from it.
/// <para>
/// Rejects two intervals of the same product that overlap, at construction time: two prices
/// claiming the same instant is always a data bug (a parser or normalization defect), never a
/// legitimate market condition. A gap is not rejected - real source data can legitimately have
/// one (a missing published hour), and "has a gap" is not the same claim as "is broken." See
/// decision 0061.
/// </para>
/// </summary>
public sealed class HistoricalReplay : IPriceEngine
{
    private readonly Dictionary<PriceProduct, List<PriceInterval>> _byProduct;

    public HistoricalReplay(IEnumerable<PriceInterval> intervals)
    {
        ArgumentNullException.ThrowIfNull(intervals);

        _byProduct = intervals
            .GroupBy(interval => interval.Product)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(interval => interval.IntervalStartUtc).ToList());

        foreach ((PriceProduct product, List<PriceInterval> series) in _byProduct)
        {
            for (int index = 1; index < series.Count; index++)
            {
                if (series[index].IntervalStartUtc < series[index - 1].IntervalEndUtc)
                {
                    throw new ArgumentException(
                        $"{product}: the interval starting {series[index].IntervalStartUtc:O} overlaps " +
                        $"the prior one, which ends {series[index - 1].IntervalEndUtc:O}.",
                        nameof(intervals));
                }
            }
        }
    }

    public IReadOnlyList<PriceInterval> Prices(PriceProduct product, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        if (toUtc < fromUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(toUtc), toUtc, "toUtc must not precede fromUtc.");
        }

        if (!_byProduct.TryGetValue(product, out List<PriceInterval>? series))
        {
            return [];
        }

        return series
            .Where(interval => interval.IntervalStartUtc < toUtc && interval.IntervalEndUtc > fromUtc)
            .ToList();
    }
}
