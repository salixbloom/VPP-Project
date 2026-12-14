namespace Sim.Host;

/// <summary>Monotonic host time spent waiting for a completed step's broker acknowledgements.</summary>
internal sealed class PublishLag(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private long _sealedTimestamp;
    private int _pendingMessages;
    private double _lastAckSeconds;
    private double _maximumAckSeconds;

    internal void Seal(int count)
    {
        lock (_gate)
        {
            _sealedTimestamp = clock.GetTimestamp();
            _pendingMessages = count;
        }
    }

    internal double Acknowledge()
    {
        lock (_gate)
        {
            _lastAckSeconds = clock.GetElapsedTime(_sealedTimestamp).TotalSeconds;
            _maximumAckSeconds = Math.Max(_maximumAckSeconds, _lastAckSeconds);
            _pendingMessages--;
            return _lastAckSeconds;
        }
    }

    internal PublishLagSnapshot Snapshot()
    {
        lock (_gate)
        {
            double age = _pendingMessages > 0 ? clock.GetElapsedTime(_sealedTimestamp).TotalSeconds : 0;
            return new PublishLagSnapshot(_pendingMessages, age, _lastAckSeconds, _maximumAckSeconds);
        }
    }
}

internal sealed record PublishLagSnapshot(
    int PendingMessages, double OldestPendingSeconds, double LastAcknowledgementSeconds, double MaximumAcknowledgementSeconds);
