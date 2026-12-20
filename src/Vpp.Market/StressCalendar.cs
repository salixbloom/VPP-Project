namespace Vpp.Market;

/// <summary>
/// PLAN-phase2.md 3.1: marks the <c>topNPerSeason</c> highest-priced intervals within each
/// meteorological season as stress events. Capacity commitments (3.5) are tested against these.
/// </summary>
public static class StressCalendar
{
    /// <summary>
    /// The intervals in <paramref name="series"/> whose price ranks in the top
    /// <paramref name="topNPerSeason"/> within its own (product, season, year) group. Ties at the
    /// cutoff break by earliest start time, so the result is deterministic regardless of input
    /// order.
    /// </summary>
    public static IReadOnlySet<PriceInterval> Flag(IEnumerable<PriceInterval> series, int topNPerSeason)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (topNPerSeason <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(topNPerSeason), topNPerSeason, "Must flag at least one interval per season.");
        }

        return series
            .GroupBy(interval => (interval.Product, Season: SeasonOf(interval.IntervalStartUtc)))
            .SelectMany(group => group
                .OrderByDescending(interval => interval.Price)
                .ThenBy(interval => interval.IntervalStartUtc)
                .Take(topNPerSeason))
            .ToHashSet();
    }

    /// <summary>
    /// Meteorological seasons: Dec-Feb winter, Mar-May spring, Jun-Aug summer, Sep-Nov fall.
    /// December is grouped with the following January/February's calendar year, so a single
    /// winter is never split across two groups.
    /// </summary>
    private static (int Year, int Index) SeasonOf(DateTimeOffset startUtc)
    {
        int month = startUtc.Month;
        int index = month switch
        {
            12 or 1 or 2 => 0,
            3 or 4 or 5 => 1,
            6 or 7 or 8 => 2,
            _ => 3,
        };
        int year = month == 12 ? startUtc.Year + 1 : startUtc.Year;
        return (year, index);
    }
}
