namespace Sim.Core;

/// <summary>
/// An <see cref="ITimer"/> that fires on simulation time rather than wall-clock time, so a timer
/// scheduled for "30 sim-seconds from now" fires at exactly that sim moment whether the clock is
/// running in real time, at 60x, or as fast as the engine can go
/// (<c>PLAN.md</c> 0.5).
/// <para>
/// Due times are stored as absolute sim seconds, not as remaining durations, so a speed change
/// cannot shift them.
/// </para>
/// </summary>
internal sealed class SimTimer : ITimer
{
    private readonly SimTimeProvider _provider;
    private readonly TimerCallback _callback;
    private readonly object? _state;
    private readonly object _gate = new();

    private long _dueAtSeconds;
    private long _periodSeconds;
    private bool _armed;
    private bool _disposed;

    internal SimTimer(SimTimeProvider provider, TimerCallback callback, object? state)
    {
        _provider = provider;
        _callback = callback;
        _state = state;
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    /// <inheritdoc />
    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }
        }

        Schedule(_provider.SimTimeSeconds, dueTime, period);
        return true;
    }

    internal void Schedule(long nowSeconds, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                _armed = false;
                return;
            }

            // Sub-second resolution is not representable: decision 0004 fixes the physics step at
            // 1 s, so a timer finer than that would fire at an indeterminate moment. Rounding up
            // guarantees "not before the requested time", which is the safer direction.
            _dueAtSeconds = nowSeconds + (long)Math.Ceiling(dueTime.TotalSeconds);
            _periodSeconds = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero
                ? 0
                : (long)Math.Ceiling(period.TotalSeconds);
            _armed = true;
        }
    }

    internal bool IsDueAt(long nowSeconds)
    {
        lock (_gate)
        {
            return _armed && !_disposed && nowSeconds >= _dueAtSeconds;
        }
    }

    /// <summary>
    /// Re-arms a periodic timer after firing. Returns false when the timer is finished and should
    /// be dropped.
    /// <para>
    /// A single advance can skip past several periods - at "as fast as possible" the clock may
    /// jump an hour at once. The due time is advanced past <paramref name="nowSeconds"/> rather
    /// than firing once per missed period, so a large jump cannot produce a storm of callbacks.
    /// That is a deliberate choice, recorded in 0031.
    /// </para>
    /// </summary>
    internal bool Reschedule(long nowSeconds)
    {
        lock (_gate)
        {
            if (_disposed || _periodSeconds <= 0)
            {
                _armed = false;
                return false;
            }

            long next = _dueAtSeconds + _periodSeconds;
            if (next <= nowSeconds)
            {
                long missed = (nowSeconds - _dueAtSeconds) / _periodSeconds;
                next = _dueAtSeconds + ((missed + 1) * _periodSeconds);
            }

            _dueAtSeconds = next;
            return true;
        }
    }

    internal void Fire()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        _callback(_state);
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            _armed = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _armed = false;
        }

        _provider.Remove(this);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
