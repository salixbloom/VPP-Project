using System.Collections.Concurrent;
using Contracts.V1;

namespace Vpp.Ingest;

/// <summary>Latest meter interval per home for the operator map.</summary>
internal sealed class HomeMapState
{
    private readonly ConcurrentDictionary<uint, MeterReading> _meters = new();

    internal void Record(MeterInterval interval)
    {
        if (interval.IntervalDurationSeconds == 0)
        {
            return;
        }

        long end = interval.IntervalStartSeconds + interval.IntervalDurationSeconds;
        double kw = (interval.ImportKwh - interval.ExportKwh) * 3600 / interval.IntervalDurationSeconds;
        if (!float.IsFinite((float)kw))
        {
            return;
        }

        MeterReading reading = new(end, (float)kw);
        _meters.AddOrUpdate(interval.HomeId, static (_, sample) => sample,
            static (_, previous, sample) => previous.EndSeconds > sample.EndSeconds ? previous : sample, reading);
    }

    internal MeterReading? Latest(uint homeId, long now) =>
        _meters.TryGetValue(homeId, out MeterReading reading) && reading.EndSeconds <= now ? reading : null;

    internal readonly record struct MeterReading(long EndSeconds, float NetKw);
}
