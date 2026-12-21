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
    private volatile bool _heatSpikeSupported;
    private int _heatSpikeRequested;
    private long _heatSpikeEndSeconds = -1;

    /// <summary>While true, the publish loop stops advancing entirely - the sim's own clock stands still.</summary>
    public bool Paused => _paused;

    /// <summary>
    /// While true, the simulator keeps advancing, with device telemetry and the clock suppressed.
    /// In city mode the settlement intervals and grid safety messages retain their reliable path.
    /// </summary>
    public bool CommsOutage => _commsOutage;

    /// <summary>Multiplies the publish loop's own pacing delay - above 1 runs faster, below 1 slower.</summary>
    public double SpeedMultiplier => Volatile.Read(ref _speedMultiplier);
    public bool HeatSpikeSupported => _heatSpikeSupported;
    public bool HeatSpikePending => Volatile.Read(ref _heatSpikeRequested) != 0;
    public long HeatSpikeEndSeconds => Interlocked.Read(ref _heatSpikeEndSeconds);

    internal void InitializeSpeed(double speed) => Volatile.Write(ref _speedMultiplier, speed);
    internal void EnableHeatSpike() => _heatSpikeSupported = true;
    internal bool TakeHeatSpikeRequest() => Interlocked.Exchange(ref _heatSpikeRequested, 0) != 0;
    internal void ReportHeatSpikeEnd(long endSeconds) => Interlocked.Exchange(ref _heatSpikeEndSeconds, endSeconds);

    public bool RequestHeatSpike()
    {
        if (!HeatSpikeSupported)
        {
            return false;
        }

        Interlocked.Exchange(ref _heatSpikeRequested, 1);
        return true;
    }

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
