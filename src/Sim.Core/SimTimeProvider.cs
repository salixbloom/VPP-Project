using System.Globalization;

namespace Sim.Core;

/// <summary>
/// How the simulation clock is advancing. Mirrors <c>spokanevpp.v1.ClockMode</c> without
/// depending on it: the wire enum lives in <c>Contracts</c>, which carries a protobuf dependency
/// that has no business in the hot path (see <c>docs/decisions/0031-sim-time-provider.md</c>).
/// </summary>
public enum SimClockMode
{
    /// <summary>Not set.</summary>
    Unspecified = 0,

    /// <summary>One simulated second per wall-clock second.</summary>
    RealTime = 1,

    /// <summary><see cref="SimTimeProvider.SpeedMultiplier"/> simulated seconds per wall second.</summary>
    Scaled = 2,

    /// <summary>Advance as fast as the engine can compute.</summary>
    AsFastAsPossible = 3,

    /// <summary>Not advancing.</summary>
    Paused = 4,

    /// <summary>Advancing one step at a time, under external control.</summary>
    SingleStep = 5,
}

/// <summary>
/// A <see cref="TimeProvider"/> driven by simulation time rather than the wall clock
/// (<c>PLAN.md</c> 0.5). Decision 0003: sim time is a count of seconds since a fixed epoch.
/// <para>
/// <b>Monotonic within a run.</b> A command carrying an earlier sim time than the current one is
/// <i>ignored</i>, not applied and not thrown: this clock follows broadcast
/// <c>ClockState</c> messages, which can arrive late or out of order, and a subscriber must not
/// rewind or crash because of delivery order. That makes the monotonicity property structural
/// rather than something callers must maintain.
/// </para>
/// <para>
/// <b>A new run resets time.</b> <c>ClockState.run_id</c> increments on every scenario restart,
/// so a command with a higher run id legitimately moves time backwards and discards pending
/// timers. Monotonicity therefore holds <i>within</i> a run id, which is the only place it can
/// hold at all.
/// </para>
/// </summary>
public sealed class SimTimeProvider : TimeProvider
{
    private readonly DateTimeOffset _epoch;
    private readonly object _gate = new();
    private readonly List<SimTimer> _timers = [];

    private long _simTimeSeconds;
    private uint _runId;
    private SimClockMode _mode = SimClockMode.Paused;
    private double _speedMultiplier = 1.0;

    /// <summary>Creates a clock sitting at zero sim-seconds past <paramref name="epoch"/>.</summary>
    /// <param name="epoch">
    /// The instant sim-second zero corresponds to. Fixed for the life of a scenario.
    /// </param>
    public SimTimeProvider(DateTimeOffset epoch)
    {
        _epoch = epoch;
    }

    /// <summary>The epoch sim-second zero corresponds to.</summary>
    public DateTimeOffset Epoch => _epoch;

    /// <summary>Current sim time in seconds since <see cref="Epoch"/>.</summary>
    public long SimTimeSeconds
    {
        get
        {
            lock (_gate)
            {
                return _simTimeSeconds;
            }
        }
    }

    /// <summary>The current clock mode.</summary>
    public SimClockMode Mode
    {
        get
        {
            lock (_gate)
            {
                return _mode;
            }
        }
    }

    /// <summary>
    /// Simulated seconds per wall-clock second. Meaningful only for
    /// <see cref="SimClockMode.Scaled"/>, but retained across mode changes so a pause and resume
    /// returns to the same speed.
    /// </summary>
    public double SpeedMultiplier
    {
        get
        {
            lock (_gate)
            {
                return _speedMultiplier;
            }
        }
    }

    /// <summary>The run this clock is following. Increments on scenario restart.</summary>
    public uint RunId
    {
        get
        {
            lock (_gate)
            {
                return _runId;
            }
        }
    }

    /// <summary>
    /// Number of commands ignored for carrying an earlier sim time within the same run. Exposed
    /// so that silently dropping them is observable rather than invisible - a steadily climbing
    /// count means messages are arriving out of order.
    /// </summary>
    public long IgnoredRewindCount { get; private set; }

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => _epoch.AddSeconds(SimTimeSeconds);

    /// <summary>
    /// Applies a clock command. Returns true if it moved time or changed the clock, false if it
    /// was ignored as a rewind within the same run.
    /// </summary>
    /// <param name="runId">The run the command belongs to.</param>
    /// <param name="simTimeSeconds">Sim time the command reports. Must not be negative.</param>
    /// <param name="mode">The mode to adopt.</param>
    /// <param name="speedMultiplier">
    /// Simulated seconds per wall second. Ignored unless <paramref name="mode"/> is
    /// <see cref="SimClockMode.Scaled"/>; must be finite and positive when it is.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="simTimeSeconds"/> is negative, or the multiplier is unusable for
    /// <see cref="SimClockMode.Scaled"/>.
    /// </exception>
    public bool Apply(uint runId, long simTimeSeconds, SimClockMode mode, double speedMultiplier = 1.0)
    {
        if (simTimeSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(simTimeSeconds), simTimeSeconds, "Sim time cannot be negative.");
        }

        if (mode == SimClockMode.Scaled
            && (!double.IsFinite(speedMultiplier) || speedMultiplier <= 0.0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(speedMultiplier), speedMultiplier,
                "A scaled clock needs a finite, strictly positive multiplier.");
        }

        List<SimTimer>? due = null;

        lock (_gate)
        {
            if (runId < _runId)
            {
                // A command from a run we have already moved past. Stale by definition.
                IgnoredRewindCount++;
                return false;
            }

            if (runId > _runId)
            {
                // Scenario restart: time legitimately resets, and anything scheduled against the
                // old run is meaningless.
                _runId = runId;
                _simTimeSeconds = simTimeSeconds;
                _mode = mode;
                if (mode == SimClockMode.Scaled)
                {
                    _speedMultiplier = speedMultiplier;
                }

                foreach (SimTimer timer in _timers)
                {
                    timer.Cancel();
                }

                _timers.Clear();
                return true;
            }

            if (simTimeSeconds < _simTimeSeconds)
            {
                // Same run, earlier time: a late or duplicated message. Mode and speed are not
                // applied either, because the whole command describes a moment already passed.
                IgnoredRewindCount++;
                return false;
            }

            _simTimeSeconds = simTimeSeconds;
            _mode = mode;
            if (mode == SimClockMode.Scaled)
            {
                _speedMultiplier = speedMultiplier;
            }

            due = CollectDue(simTimeSeconds);
        }

        // Callbacks run outside the lock: a callback that touches this provider would otherwise
        // deadlock, and PLAN.md 0.5 requires timers to fire at the correct sim time at any speed,
        // not to hold the clock while they do.
        if (due is not null)
        {
            foreach (SimTimer timer in due)
            {
                timer.Fire();
            }
        }

        return true;
    }

    /// <summary>
    /// Convenience overload for the common case of advancing within the current run without
    /// changing mode.
    /// </summary>
    public bool AdvanceTo(long simTimeSeconds) =>
        Apply(RunId, simTimeSeconds, Mode, SpeedMultiplier);

    /// <inheritdoc />
    public override ITimer CreateTimer(
        TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);

        if (dueTime != Timeout.InfiniteTimeSpan && dueTime < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(dueTime), dueTime, "Due time cannot be negative.");
        }

        if (period != Timeout.InfiniteTimeSpan && period < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(period), period, "Period cannot be negative.");
        }

        var timer = new SimTimer(this, callback, state);
        lock (_gate)
        {
            timer.Schedule(_simTimeSeconds, dueTime, period);
            _timers.Add(timer);
        }

        return timer;
    }

    private List<SimTimer>? CollectDue(long now)
    {
        List<SimTimer>? due = null;

        for (int i = _timers.Count - 1; i >= 0; i--)
        {
            SimTimer timer = _timers[i];
            if (timer.IsDisposed)
            {
                _timers.RemoveAt(i);
                continue;
            }

            if (!timer.IsDueAt(now))
            {
                continue;
            }

            (due ??= []).Add(timer);

            if (!timer.Reschedule(now))
            {
                _timers.RemoveAt(i);
            }
        }

        return due;
    }

    internal void Remove(SimTimer timer)
    {
        lock (_gate)
        {
            _timers.Remove(timer);
        }
    }

    internal string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"run {RunId} at {SimTimeSeconds}s, {Mode}, x{SpeedMultiplier}");
}
