namespace Sim.Core;

/// <summary>
/// Advances a <see cref="SimTimeProvider"/> from wall-clock time according to the current mode
/// (<c>PLAN.md</c> 0.5). This is the authoritative side of the clock: the scenario host runs a
/// driver and publishes <c>ClockState</c>; every other service merely follows those messages.
/// <para>
/// The wall clock arrives as an injected <see cref="TimeProvider"/> so tests can drive it with
/// <c>FakeTimeProvider</c> - no sleeping, and no dependence on real elapsed time
/// (<c>AGENTS.md</c> bans both).
/// </para>
/// <para>
/// Only <see cref="SimClockMode.RealTime"/> and <see cref="SimClockMode.Scaled"/> derive sim time
/// from wall time. <see cref="SimClockMode.Paused"/> does not advance;
/// <see cref="SimClockMode.SingleStep"/> and <see cref="SimClockMode.AsFastAsPossible"/> advance
/// only when the engine says so, via <see cref="Step"/> - for those, elapsed wall time is
/// meaningless, because the point is to run faster or slower than it.
/// </para>
/// </summary>
public sealed class SimClockDriver
{
    private readonly SimTimeProvider _sim;
    private readonly TimeProvider _wall;

    private long _lastWallTimestamp;

    /// <summary>Fractional sim-seconds not yet applied, so slow ticks are not rounded away.</summary>
    private double _carrySeconds;

    /// <summary>Creates a driver.</summary>
    /// <param name="sim">The clock to advance.</param>
    /// <param name="wall">
    /// The wall clock. Inject <c>FakeTimeProvider</c> in tests and <see cref="TimeProvider.System"/>
    /// in production.
    /// </param>
    public SimClockDriver(SimTimeProvider sim, TimeProvider wall)
    {
        ArgumentNullException.ThrowIfNull(sim);
        ArgumentNullException.ThrowIfNull(wall);

        _sim = sim;
        _wall = wall;
        _lastWallTimestamp = wall.GetTimestamp();
    }

    /// <summary>
    /// Converts wall time elapsed since the previous call into sim time and applies it. Returns
    /// the resulting sim time in seconds.
    /// <para>
    /// Wall time is always consumed, even in a mode that ignores it, so that resuming from a pause
    /// does not suddenly apply the whole paused interval.
    /// </para>
    /// </summary>
    public long Tick()
    {
        long now = _wall.GetTimestamp();
        double wallSeconds = _wall.GetElapsedTime(_lastWallTimestamp, now).TotalSeconds;
        _lastWallTimestamp = now;

        SimClockMode mode = _sim.Mode;
        double simSeconds = mode switch
        {
            SimClockMode.RealTime => wallSeconds,
            SimClockMode.Scaled => wallSeconds * _sim.SpeedMultiplier,
            _ => 0.0,
        };

        if (simSeconds <= 0.0)
        {
            // Paused, single-step and as-fast-as-possible deliberately discard the elapsed wall
            // time rather than banking it.
            _carrySeconds = 0.0;
            return _sim.SimTimeSeconds;
        }

        _carrySeconds += simSeconds;
        long whole = (long)Math.Floor(_carrySeconds);
        if (whole <= 0)
        {
            // Less than a full sim-second has accumulated. Decision 0004 fixes the step at 1 s, so
            // the remainder is carried rather than dropped - at 0.5x a one-second tick would
            // otherwise never advance anything.
            return _sim.SimTimeSeconds;
        }

        _carrySeconds -= whole;
        _sim.AdvanceTo(_sim.SimTimeSeconds + whole);
        return _sim.SimTimeSeconds;
    }

    /// <summary>
    /// Advances sim time by an explicit number of seconds, independent of the wall clock. This is
    /// how <see cref="SimClockMode.SingleStep"/> and <see cref="SimClockMode.AsFastAsPossible"/>
    /// move: the engine computes a step and then reports how far it got.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="seconds"/> is not positive. Stepping backwards is not a step; use a new run.
    /// </exception>
    public long Step(long seconds)
    {
        if (seconds <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(seconds), seconds, "A step must advance by at least one second.");
        }

        _sim.AdvanceTo(_sim.SimTimeSeconds + seconds);
        return _sim.SimTimeSeconds;
    }

    /// <summary>
    /// Discards wall time accumulated since the last <see cref="Tick"/>, without advancing. Call
    /// after a long stall so the next tick does not apply the stall as simulated time.
    /// </summary>
    public void ResetWallBaseline()
    {
        _lastWallTimestamp = _wall.GetTimestamp();
        _carrySeconds = 0.0;
    }
}
