using Contracts.V1;

namespace Vpp.Settlement;

/// <summary>
/// PLAN-phase2.md 3.2: "measure delivery from MeterInterval data against a baseline (the home's
/// own recent average for that hour; keep it simple)."
/// </summary>
public static class DeliveryMeasurement
{
    /// <summary>
    /// How much less (or more, if negative) net energy <paramref name="eventInterval"/> drew than
    /// <paramref name="baselineIntervals"/>' own average - decision 0001's sign convention means a
    /// positive result is a real demand reduction (or export increase): the home delivered that
    /// much capacity to the grid relative to what it would ordinarily have drawn.
    /// </summary>
    public static decimal MeasuredDeliveryKwh(
        IReadOnlyList<MeterInterval> baselineIntervals, MeterInterval eventInterval)
    {
        ArgumentNullException.ThrowIfNull(baselineIntervals);
        ArgumentNullException.ThrowIfNull(eventInterval);
        if (baselineIntervals.Count == 0)
        {
            throw new ArgumentException("At least one baseline interval is required.", nameof(baselineIntervals));
        }

        decimal baselineNetKwh = baselineIntervals.Average(interval => NetKwh(interval));
        return baselineNetKwh - NetKwh(eventInterval);
    }

    /// <summary>
    /// The simple baseline PLAN-phase2.md 3.2 asks for: every interval in <paramref name="history"/>
    /// for the same home, starting at the same hour of day as <paramref name="eventInterval"/>, on
    /// one of the <paramref name="lookbackDays"/> calendar days immediately before it. The event
    /// interval itself is never included, even if present in <paramref name="history"/>.
    /// </summary>
    public static IReadOnlyList<MeterInterval> SelectBaseline(
        IReadOnlyList<MeterInterval> history, MeterInterval eventInterval, int lookbackDays)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(eventInterval);
        if (lookbackDays <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lookbackDays), lookbackDays, "Must look back at least one day.");
        }

        DateTimeOffset eventStart = DateTimeOffset.FromUnixTimeSeconds(eventInterval.IntervalStartSeconds);
        DateTimeOffset earliest = eventStart.AddDays(-lookbackDays);

        return history
            .Where(interval => interval.HomeId == eventInterval.HomeId
                && interval.IntervalStartSeconds != eventInterval.IntervalStartSeconds
                && SameHourOfDay(interval, eventStart)
                && DateTimeOffset.FromUnixTimeSeconds(interval.IntervalStartSeconds) >= earliest
                && DateTimeOffset.FromUnixTimeSeconds(interval.IntervalStartSeconds) < eventStart)
            .ToList();
    }

    private static bool SameHourOfDay(MeterInterval interval, DateTimeOffset eventStart) =>
        DateTimeOffset.FromUnixTimeSeconds(interval.IntervalStartSeconds).UtcDateTime.TimeOfDay
            == eventStart.UtcDateTime.TimeOfDay;

    private static decimal NetKwh(MeterInterval interval) => (decimal)interval.ImportKwh - (decimal)interval.ExportKwh;
}
