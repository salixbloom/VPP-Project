using Sim.Weather;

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

    /// <summary>How long a paused publish loop waits before it checks again.</summary>
    internal static readonly TimeSpan PausePoll = TimeSpan.FromMilliseconds(200);

    private volatile bool _paused;
    private volatile bool _commsOutage;
    private double _speedMultiplier = 1.0;
    private volatile bool _heatSpikeSupported;
    private volatile bool _waitingForVpp;
    private volatile int _homesWithoutPower;
    private WeatherAdjustment? _weatherRequest;
    private long _completedAtSeconds = -1;
    private volatile Sky? _sky;
    private int _skyRequest = -1;
    private volatile Tuple<DateTime>? _localStart;
    private volatile LiveWeatherStatus _weather = new(0, null, null, -1, 0, 1);

    /// <summary>While true, the publish loop stops advancing entirely - the sim's own clock stands still.</summary>
    public bool Paused => _paused;

    /// <summary>
    /// While true, the simulator keeps advancing, with device telemetry and the clock suppressed.
    /// In city mode the settlement intervals and grid safety messages retain their reliable path.
    /// </summary>
    public bool CommsOutage => _commsOutage;

    /// <summary>Multiplies the publish loop's own pacing delay - above 1 runs faster, below 1 slower.</summary>
    public double SpeedMultiplier => Volatile.Read(ref _speedMultiplier);

    /// <summary>True while the run is slower than asked so the VPP can keep up (decision 0083).</summary>
    public bool WaitingForVpp => _waitingForVpp;
    public int HomesWithoutPower => _homesWithoutPower;
    public bool HeatSpikeSupported => _heatSpikeSupported;
    public bool HeatSpikePending => Volatile.Read(ref _weatherRequest) is not null;
    public long HeatSpikeEndSeconds => _weather.EndSeconds;
    public LiveWeatherStatus Weather => _weather;

    /// <summary>The clouds now, worked out only when someone asks. Null when the run has none to control.</summary>
    public SkyStatus? DescribeSky() => _sky is { } sky ? CitySky.Describe(sky, _weather.SimTimeSeconds) : null;

    /// <summary>The sim second at which the scenario reached its duration, or -1 while the run can still advance.</summary>
    public long CompletedAtSeconds => Volatile.Read(ref _completedAtSeconds);
    public bool Completed => CompletedAtSeconds >= 0;

    /// <summary>The city's local date and time at sim second zero, or null when there is no scenario.</summary>
    public DateTime? LocalStart => _localStart?.Item1;

    internal void ReportCompleted(long simTimeSeconds) => Volatile.Write(ref _completedAtSeconds, simTimeSeconds);
    internal void InitializeSpeed(double speed) => Volatile.Write(ref _speedMultiplier, speed);
    internal void InitializeCalendar(DateTime? localStart) => _localStart = localStart is { } start ? new(start) : null;
    internal void InitializeSky(Sky? sky) => _sky = sky;
    internal SkyKind? TakeSkyRequest() => Interlocked.Exchange(ref _skyRequest, -1) is >= 0 and int kind ? (SkyKind)kind : null;

    public bool RequestSky(SkyKind kind)
    {
        if (_sky is null || !Enum.IsDefined(kind))
        {
            return false;
        }

        Interlocked.Exchange(ref _skyRequest, (int)kind);
        return true;
    }

    internal void EnableHeatSpike() => _heatSpikeSupported = true;
    internal WeatherAdjustment? TakeWeatherRequest() => Interlocked.Exchange(ref _weatherRequest, null);
    internal void ReportWaitingForVpp(bool waiting) => _waitingForVpp = waiting;
    internal void ReportHomesWithoutPower(int homes) => _homesWithoutPower = homes;
    internal void ReportWeather(LiveWeatherStatus weather) => _weather = weather;

    public bool RequestHeatSpike() => RequestWeather(WeatherAdjustment.HeatSpike);

    public bool RequestWeather(WeatherAdjustment adjustment)
    {
        if (!HeatSpikeSupported || (adjustment != WeatherAdjustment.Clear && !adjustment.IsValid))
        {
            return false;
        }

        Interlocked.Exchange(ref _weatherRequest, adjustment);
        return true;
    }

    public bool SetUnpaced()
    {
        if (!HeatSpikeSupported)
        {
            return false;
        }
        Volatile.Write(ref _speedMultiplier, 0);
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

internal sealed record LiveWeatherStatus(long SimTimeSeconds, float? OutdoorC, float? IrradianceWPerM2,
    long EndSeconds, float DeltaC, float SolarMultiplier);
