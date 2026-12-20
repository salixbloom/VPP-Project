namespace Vpp.Market;

/// <summary>
/// PLAN-phase2.md 3.8: "take PJM's hourly and 5-minute price shape and scale each day so its
/// on-peak average matches Mid-C's daily on-peak price." Only after 3.7 (per PLAN's own
/// ordering), and only once a real PJM day-ahead/real-time series exists to scale (decision 0061
/// left that series synthetic) - this is the scaling engine itself, usable against either.
/// </summary>
public static class NorthwestAnchoredPrices
{
    /// <summary>
    /// For each UTC calendar day present in <paramref name="pjmShape"/>, finds that day's own
    /// on-peak average (the mean price of every interval whose start hour falls in
    /// [<paramref name="onPeakStartHourUtc"/>, <paramref name="onPeakEndHourUtc"/>)) and scales
    /// every interval that day - on-peak and off-peak alike - by the ratio needed to bring that
    /// average to <paramref name="midCDailyOnPeakUsdPerMwh"/>'s value for the same day. A day
    /// with no Mid-C anchor (ICE's own real trading calendar has gaps - weekends, holidays) is
    /// returned unscaled rather than guessed: "unrepresentable" for that one day, not an error
    /// that would otherwise have to reject the whole series over a handful of missing days.
    /// </summary>
    public static IReadOnlyList<PriceInterval> Scale(
        IReadOnlyList<PriceInterval> pjmShape,
        IReadOnlyDictionary<DateOnly, decimal> midCDailyOnPeakUsdPerMwh,
        int onPeakStartHourUtc,
        int onPeakEndHourUtc)
    {
        ArgumentNullException.ThrowIfNull(pjmShape);
        ArgumentNullException.ThrowIfNull(midCDailyOnPeakUsdPerMwh);
        if (onPeakStartHourUtc is < 0 or > 23 || onPeakEndHourUtc is < 1 or > 24
            || onPeakStartHourUtc >= onPeakEndHourUtc)
        {
            throw new ArgumentException(
                "The on-peak window must be a non-empty range of hours within one day.");
        }

        List<PriceInterval> scaled = [];
        foreach (IGrouping<DateOnly, PriceInterval> day in pjmShape
            .GroupBy(interval => DateOnly.FromDateTime(interval.IntervalStartUtc.UtcDateTime)))
        {
            PriceInterval[] onPeak = [.. day.Where(interval => IsOnPeakHour(interval, onPeakStartHourUtc, onPeakEndHourUtc))];
            if (onPeak.Length == 0)
            {
                throw new ArgumentException(
                    $"{day.Key:O} has no interval within the configured on-peak window.");
            }

            decimal pjmOnPeakAverage = onPeak.Average(interval => interval.Price);
            decimal scale = midCDailyOnPeakUsdPerMwh.TryGetValue(day.Key, out decimal midC) && pjmOnPeakAverage != 0m
                ? midC / pjmOnPeakAverage
                : 1m;

            scaled.AddRange(day.Select(interval => interval with { Price = interval.Price * scale }));
        }

        return scaled;
    }

    private static bool IsOnPeakHour(PriceInterval interval, int startHour, int endHour)
    {
        int hour = interval.IntervalStartUtc.UtcDateTime.Hour;
        return hour >= startHour && hour < endHour;
    }
}
