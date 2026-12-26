using System.Globalization;
using System.Text;

namespace Dashboard.Services;

/// <summary>One plotted point: the average over a fixed slice of sim time.</summary>
internal sealed record ChartPoint(double X, PowerSample Power);

/// <summary>A stretch of time with no readings.</summary>
internal sealed record ChartGap(double X, double Width);

/// <summary>One shaded VPP call.</summary>
internal sealed record ChartCall(double X, double Width, LiveEventDto Call);

/// <summary>Lays out the day's supply and demand in the chart's own coordinates.</summary>
internal sealed class DayChartModel
{
    public const double Left = 52;
    public const double Right = 990;
    public const double Top = 34;
    public const double Bottom = 226;
    private const int Buckets = 180;
    private const long Hour = 3600;

    private DayChartModel(long start, long end, double maxKw, double step, IReadOnlyList<ChartPoint> points, IReadOnlyList<ChartCall> calls)
    {
        Start = start;
        End = end;
        MaxKw = maxKw;
        StepKw = step;
        Points = points;
        Calls = calls;
        Gaps = [.. points.Skip(1).Select((point, index) => (Before: points[index].X, Point: point)).Where(pair => pair.Point.Power.AfterGap)
            .Select(pair => new ChartGap(pair.Before, pair.Point.X - pair.Before))];
    }

    public long Start { get; }
    public long End { get; }
    public double MaxKw { get; }
    public double StepKw { get; }
    public IReadOnlyList<ChartPoint> Points { get; }
    public IReadOnlyList<ChartCall> Calls { get; }
    public IReadOnlyList<ChartGap> Gaps { get; }

    public static DayChartModel? Build(IReadOnlyList<PowerSample> history, LiveEventFeedDto? feed)
    {
        if (history.Count < 2)
        {
            return null;
        }

        long last = history[^1].SimTimeSeconds;
        long start = Math.Max(history[0].SimTimeSeconds, last - (24 * Hour));
        LiveEventDto[] nearby = [.. (feed?.Events ?? []).Where(call => call.EndSeconds() > start && call.EndSeconds() <= start + (24 * Hour))];
        long end = Math.Max(Math.Max(last, start + Hour), nearby.Select(call => call.EndSeconds()).DefaultIfEmpty(0).Max());

        // Slices sit on fixed sim times, so points already drawn do not shift as the day grows.
        long slice = Math.Max(1, (end - start + Buckets - 1) / Buckets);
        double X(double time) => Left + ((time - start) / (end - start) * (Right - Left));
        ChartPoint[] points = [.. history.Where(sample => sample.SimTimeSeconds >= start).GroupBy(sample => sample.SimTimeSeconds / slice)
            .Select(group => new ChartPoint(X(group.Average(sample => (double)sample.SimTimeSeconds)), new PowerSample(
                (long)group.Average(sample => (double)sample.SimTimeSeconds), group.Average(sample => sample.UsedKw),
                group.Average(sample => sample.SolarKw), group.Average(sample => sample.VppKw), group.Average(sample => sample.BatteryKw),
                group.Average(sample => sample.SunPercent), group.Any(sample => sample.AfterGap))))];
        double peak = Math.Max(1, points.Max(point => Total(point.Power)));
        double step = NiceStep(peak / 4);
        return new DayChartModel(start, end, Math.Ceiling(peak / step) * step, step, points,
            [.. nearby.OrderBy(call => call.TriggerSimTimeSeconds).Select(call =>
            {
                double left = X(Math.Max(start, call.TriggerSimTimeSeconds));
                return new ChartCall(left, Math.Max(1, X(call.EndSeconds()) - left), call);
            })]);
    }

    /// <summary>Everything supplied: what the city uses, plus any surplus sent out.</summary>
    public static double Total(PowerSample power) => power.GridKw + power.SolarKw + power.VppKw + power.BatteryKw;

    public double XOf(long time) => Left + ((double)(time - Start) / (End - Start) * (Right - Left));
    public double YOf(double kw) => Bottom - (kw / MaxKw * (Bottom - Top));

    /// <summary>A filled band between two stacked totals.</summary>
    public string Band(Func<PowerSample, double> lower, Func<PowerSample, double> upper)
    {
        StringBuilder path = new();
        for (int start = 0, end; start < Points.Count; start = end)
        {
            end = NextGap(start);
            for (int index = start; index < end; index++)
            {
                Append(path, index == start ? 'M' : 'L', Points[index].X, YOf(upper(Points[index].Power)));
            }

            for (int index = end - 1; index >= start; index--)
            {
                Append(path, 'L', Points[index].X, YOf(lower(Points[index].Power)));
            }

            path.Append('Z');
        }

        return path.ToString();
    }

    private int NextGap(int start)
    {
        int end = start + 1;
        while (end < Points.Count && !Points[end].Power.AfterGap)
        {
            end++;
        }

        return end;
    }

    public string Line(Func<PowerSample, double> value)
    {
        StringBuilder path = new();
        foreach (ChartPoint point in Points)
        {
            Append(path, path.Length == 0 || point.Power.AfterGap ? 'M' : 'L', point.X, YOf(value(point.Power)));
        }

        return path.ToString();
    }

    /// <summary>Whole local hours, or whole sim hours without a calendar, at a spacing that leaves room for labels.</summary>
    public IEnumerable<long> Hours(SimClock clock)
    {
        long offset = (long)(clock.LocalStart?.TimeOfDay.TotalSeconds ?? 0);
        long every = (End - Start) switch
        {
            <= 2 * Hour => Hour / 4,
            <= 8 * Hour => Hour,
            <= 14 * Hour => 2 * Hour,
            _ => 3 * Hour,
        };
        for (long time = ((Start + offset + every - 1) / every * every) - offset; time <= End; time += every)
        {
            yield return time;
        }
    }

    internal static double NiceStep(double raw)
    {
        double power = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double ratio = raw / power;
        return power * (ratio <= 1 ? 1 : ratio <= 2 ? 2 : ratio <= 2.5 ? 2.5 : ratio <= 5 ? 5 : 10);
    }

    private static void Append(StringBuilder path, char command, double x, double y) =>
        path.Append(command).Append(x.ToString("0.#", CultureInfo.InvariantCulture)).Append(' ')
            .Append(y.ToString("0.#", CultureInfo.InvariantCulture));
}
