namespace Sim.Host;

/// <summary>
/// PLAN-phase2.md 4's dashboard controls - start, pause, change speed, inject a comms outage -
/// as a shared, mutable surface <see cref="TelemetryPublisher"/>'s own publish loop checks every
/// iteration. Deliberately plain fields behind <see cref="Volatile"/> rather than a lock: every
/// read and write here is a single value, never a multi-step update, so there is nothing a lock
/// would protect that a volatile read/write does not already.
/// </summary>
internal sealed class SimControlState
{
    private const double MinSpeedMultiplier = 0.1;
    private const double MaxSpeedMultiplier = 100.0;

    private volatile bool _paused;
    private volatile bool _commsOutage;
    private double _speedMultiplier = 1.0;

    /// <summary>While true, the publish loop stops advancing entirely - the sim's own clock stands still.</summary>
    public bool Paused => _paused;

    /// <summary>
    /// While true, the publish loop keeps stepping and advancing sim time, but stops actually
    /// publishing - a real comms outage, not a paused sim. This is exactly the shape decision
    /// 0060's closed-loop driver already catches up from for free: no message arrives until this
    /// ends, and the next one that does carries every reading that became due in between.
    /// </summary>
    public bool CommsOutage => _commsOutage;

    /// <summary>Multiplies the publish loop's own pacing delay - above 1 runs faster, below 1 slower.</summary>
    public double SpeedMultiplier => Volatile.Read(ref _speedMultiplier);

    public void Pause() => _paused = true;

    public void Resume() => _paused = false;

    public void StartCommsOutage() => _commsOutage = true;

    public void EndCommsOutage() => _commsOutage = false;

    public void SetSpeed(double multiplier)
    {
        if (!double.IsFinite(multiplier) || multiplier is < MinSpeedMultiplier or > MaxSpeedMultiplier)
        {
            throw new ArgumentOutOfRangeException(
                nameof(multiplier), multiplier, $"Must be finite and within [{MinSpeedMultiplier}, {MaxSpeedMultiplier}].");
        }

        Volatile.Write(ref _speedMultiplier, multiplier);
    }
}
