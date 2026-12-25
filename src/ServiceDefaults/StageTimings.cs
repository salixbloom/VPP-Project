using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;

namespace ServiceDefaults;

/// <summary>
/// How long each part of a service takes (decision 0087). Always on: a measurement is two clock
/// reads and a few atomic writes. Stages wrap whole batches and steps, never single readings.
/// </summary>
public static class StageTimings
{
    private static readonly ConcurrentDictionary<string, Stage> Stages = new(StringComparer.Ordinal);
    private static readonly string Build = Assembly.GetEntryAssembly()
        ?.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "unknown";

    /// <summary>The stage with this name. Names read "group/part", and one group's parts print together.</summary>
    public static Stage Stage(string name) => Stages.GetOrAdd(name, static _ => new Stage());

    /// <summary>Everything measured since the process started. Subtract two of these to time a period.</summary>
    public static ProfileSnapshot Snapshot() => new(
        Build, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, Environment.CpuUsage.TotalTime.TotalSeconds,
        GC.GetTotalPauseDuration().TotalSeconds, GC.CollectionCount(2), GC.GetTotalAllocatedBytes(), Environment.WorkingSet,
        Stages.ToDictionary(pair => pair.Key, pair => pair.Value.Read(), StringComparer.Ordinal));
}

/// <summary>One timed part of a service. Safe to measure from any thread, and to overlap itself.</summary>
public sealed class Stage
{
    private readonly long[] _bins = new long[StageReading.BinCount];
    private long _ticks;
    private long _longest;

    /// <summary>Times until the result is disposed, including across an <c>await</c>.</summary>
    public StageScope Measure() => new(this, Stopwatch.GetTimestamp());

    /// <summary>Records one duration.</summary>
    public void Record(TimeSpan duration)
    {
        long ticks = Math.Max(0, duration.Ticks);
        Interlocked.Increment(ref _bins[StageReading.BinOf(ticks)]);
        Interlocked.Add(ref _ticks, ticks);
        long longest = Volatile.Read(ref _longest);
        while (ticks > longest)
        {
            long seen = Interlocked.CompareExchange(ref _longest, ticks, longest);
            if (seen == longest)
            {
                break;
            }

            longest = seen;
        }
    }

    internal StageReading Read()
    {
        Dictionary<int, long> bins = [];
        for (int bin = 0; bin < _bins.Length; bin++)
        {
            if (Volatile.Read(ref _bins[bin]) is > 0 and long count)
            {
                bins.Add(bin, count);
            }
        }

        return new StageReading(Interlocked.Read(ref _ticks), Volatile.Read(ref _longest), bins);
    }
}

/// <summary>A running measurement of one stage.</summary>
public readonly record struct StageScope(Stage Stage, long Started) : IDisposable
{
    /// <summary>Ends the measurement.</summary>
    public void Dispose() => Stage?.Record(Stopwatch.GetElapsedTime(Started));
}

/// <summary>A stage's durations, in 100 ns ticks, grouped into bins at most an eighth apart.</summary>
/// <param name="Ticks">Total time.</param>
/// <param name="LongestTicks">The longest since the process started.</param>
/// <param name="Bins">How many durations fell in each non-empty bin.</param>
public sealed record StageReading(long Ticks, long LongestTicks, IReadOnlyDictionary<int, long> Bins)
{
    internal const int BinCount = 512;
    private const int Fine = 8;

    /// <summary>How many times the stage ran.</summary>
    public long Count => Bins.Values.Sum();

    /// <summary>Total seconds. Exceeds elapsed time when a stage overlaps itself.</summary>
    public double TotalSeconds => Ticks / (double)TimeSpan.TicksPerSecond;

    /// <summary>Average milliseconds.</summary>
    public double MeanMs => Count == 0 ? 0 : Ticks / (double)TimeSpan.TicksPerMillisecond / Count;

    /// <summary>The milliseconds that this share of runs did not exceed, at most an eighth too high.</summary>
    public double PercentileMs(double share)
    {
        long wanted = (long)Math.Ceiling(Count * share);
        foreach ((int bin, long count) in Bins.OrderBy(pair => pair.Key))
        {
            wanted -= count;
            if (wanted <= 0)
            {
                return UpperTicks(bin) / (double)TimeSpan.TicksPerMillisecond;
            }
        }

        return 0;
    }

    /// <summary>Only what was added after <paramref name="earlier"/>. The longest stays that of the whole run.</summary>
    public StageReading Since(StageReading? earlier) => earlier is null ? this : new(Ticks - earlier.Ticks, LongestTicks,
        Bins.Select(pair => (pair.Key, Count: pair.Value - earlier.Bins.GetValueOrDefault(pair.Key)))
            .Where(pair => pair.Count > 0).ToDictionary(pair => pair.Key, pair => pair.Count));

    // Values under 8 get a bin each. Above that, every doubling is split into 8.
    internal static int BinOf(long ticks)
    {
        if (ticks < Fine)
        {
            return (int)ticks;
        }

        int shift = BitOperations.Log2((ulong)ticks) - 3;
        return (Fine * shift) + (int)(ticks >> shift);
    }

    internal static long UpperTicks(int bin)
    {
        if (bin < 2 * Fine)
        {
            return bin;
        }

        int shift = (bin / Fine) - 1;
        return (((long)(bin % Fine) + Fine + 1) << shift) - 1;
    }
}

/// <summary>One service's timings and resource use since it started.</summary>
public sealed record ProfileSnapshot(string Build, double ClockSeconds, double CpuSeconds, double GcPauseSeconds,
    int FullCollections, long AllocatedBytes, long WorkingSetBytes, IReadOnlyDictionary<string, StageReading> Stages)
{
    /// <summary>What happened between <paramref name="earlier"/> and this.</summary>
    public ProfileSnapshot Since(ProfileSnapshot earlier)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        return new(Build, ClockSeconds - earlier.ClockSeconds, CpuSeconds - earlier.CpuSeconds,
            GcPauseSeconds - earlier.GcPauseSeconds, FullCollections - earlier.FullCollections,
            AllocatedBytes - earlier.AllocatedBytes, WorkingSetBytes,
            Stages.Select(pair => (pair.Key, Reading: pair.Value.Since(earlier.Stages.GetValueOrDefault(pair.Key))))
                .Where(pair => pair.Reading.Count > 0).ToDictionary(pair => pair.Key, pair => pair.Reading, StringComparer.Ordinal));
    }
}
