using System.Collections.Concurrent;

namespace Vpp.Ingest;

/// <summary>
/// Adds up what each battery itself delivers during a call, from its own readings (decision 0096). Sunset, air
/// conditioning and the rest of the home cannot change the figure, as they can at the home's meter.
/// </summary>
internal sealed class BatteryCallMeter
{
    /// <summary>A battery silent for longer than this is not credited for the silence.</summary>
    internal const int MaximumGapSeconds = 120;

    private readonly ConcurrentDictionary<uint, List<Span>> _spans = new();

    /// <summary>Starts metering batteries. Begin before the call is sent, so that no reading is missed.</summary>
    internal void Begin(IEnumerable<uint> devices, long start, long end)
    {
        foreach (uint device in devices)
        {
            List<Span> spans = _spans.GetOrAdd(device, static _ => []);
            lock (spans)
            {
                spans.Add(new Span(start, end));
            }
        }
    }

    /// <summary>Takes in one battery reading. Readings of batteries not on a call cost one lookup.</summary>
    internal void Observe(uint device, long time, float powerKw)
    {
        if (!_spans.TryGetValue(device, out List<Span>? spans))
        {
            return;
        }

        lock (spans)
        {
            foreach (Span span in spans)
            {
                span.Observe(time, powerKw);
            }
        }
    }

    /// <summary>What a battery delivered in the call that started at a time, and whether it has reported past the end.</summary>
    internal (double Kwh, bool Complete) Read(uint device, long start)
    {
        if (!_spans.TryGetValue(device, out List<Span>? spans))
        {
            return (0, false);
        }

        lock (spans)
        {
            return spans.Find(span => span.Start == start) is { } found ? (found.Kwh, found.Time >= found.End) : (0, false);
        }
    }

    private sealed class Span(long start, long end)
    {
        private double _supplyKw;

        internal long Start { get; } = start;
        internal long End { get; } = end;
        internal long Time { get; private set; } = start;
        internal double Kwh { get; private set; }

        internal void Observe(long time, float powerKw)
        {
            if (time <= Time || Time >= End)
            {
                return;
            }

            // A reading is sent when the power changes, so the earlier power held until now.
            if (time - Time <= MaximumGapSeconds)
            {
                Kwh += _supplyKw * (Math.Min(time, End) - Time) / 3600.0;
            }

            Time = time;
            _supplyKw = Math.Max(0, -(double)powerKw);
        }
    }
}
