using Contracts;
using Contracts.V1;

namespace Sim.Host;

/// <summary>
/// How far the VPP is behind what was published, and whether to wait for it (decision 0083). The
/// broker drops messages past its queue for a slow subscriber, 1,000 by default in Mosquitto, so a
/// run faster than the VPP would lose readings.
/// </summary>
internal sealed class VppBacklog(int circuitCount, TimeProvider clock)
{
    /// <summary>A VPP silent for this long is not listening, and nothing waits for it.</summary>
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// With no progress for this long, one step goes ahead. If the message being waited for was
    /// itself lost, the next one gets the run moving again.
    /// </summary>
    internal static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(5);

    // Half the broker's queue, less the second being sent, which leaves room for the one being read.
    private const int QueuedMessages = 500;
    private const long MaxLeadSeconds = 30;

    // Longer than the gaps between waits, so a run held back often reads as steadily held back.
    private static readonly TimeSpan HeldMemory = TimeSpan.FromSeconds(2);

    private readonly long _batches = Math.Max(0, (QueuedMessages / Math.Max(1, circuitCount)) - 1);
    private readonly Lock _gate = new();
    private long _telemetrySent;
    private long _metersSent;
    private IngestProgress _done = new();
    private long? _heardAt;
    private long _movedAt;
    private long? _heldAt;

    /// <summary>True while the run is slower than asked because the VPP cannot keep up.</summary>
    internal bool HoldingBack
    {
        get
        {
            lock (_gate)
            {
                return _heldAt is { } held && clock.GetElapsedTime(held) < HeldMemory;
            }
        }
    }

    internal void Published(string topic, long simTimeSeconds)
    {
        if (!Topics.TryParse(topic, out TopicKind kind, out _))
        {
            return;
        }

        lock (_gate)
        {
            if (kind == TopicKind.Telemetry)
            {
                _telemetrySent = simTimeSeconds;
            }
            else if (kind == TopicKind.Meters)
            {
                _metersSent = simTimeSeconds;
            }
        }
    }

    internal void Report(IngestProgress progress)
    {
        lock (_gate)
        {
            _heardAt = clock.GetTimestamp();
            if (!progress.Equals(_done))
            {
                _done = progress;
                _movedAt = _heardAt.Value;
            }
        }
    }

    /// <summary>Whether to hold the next step until the VPP has caught up.</summary>
    internal bool ShouldWait()
    {
        lock (_gate)
        {
            if (_heardAt is not { } heard || clock.GetElapsedTime(heard) > SilenceLimit
                || !(IsBehind(_telemetrySent, _done.TelemetrySimTimeSeconds, Math.Min(_batches, MaxLeadSeconds))
                    || IsBehind(_metersSent, _done.MeterSimTimeSeconds, _batches * CityTelemetry.MeterIntervalSeconds)))
            {
                return false;
            }

            long now = clock.GetTimestamp();
            _heldAt = now;
            if (clock.GetElapsedTime(_movedAt, now) > StallLimit)
            {
                _movedAt = now;
                return false;
            }

            return true;
        }
    }

    // Zero done means the VPP is not receiving that stream, so there is nothing to wait for.
    private static bool IsBehind(long sent, long done, long allowed) => done > 0 && sent - done > allowed;
}
