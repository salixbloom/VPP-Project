using Sim.Core.Engine;
using Sim.Weather;

namespace Sim.Host;

internal sealed record WeatherAdjustment(float DeltaC, float SolarMultiplier, long DurationSeconds)
{
    internal static WeatherAdjustment HeatSpike { get; } = new(8, 1, 3600);
    internal static WeatherAdjustment Clear { get; } = new(0, 1, 0);

    internal bool IsValid => float.IsFinite(DeltaC) && DeltaC is >= -30 and <= 30
        && float.IsFinite(SolarMultiplier) && SolarMultiplier is >= 0 and <= 1
        && DurationSeconds is >= 1 and <= 86400;
}

/// <summary>One operator-requested weather adjustment on the simulation clock.</summary>
internal sealed class InteractiveWeather(IWeatherSource baseline, Sky? sky = null) : IWeatherSource, ILocalSunlight
{
    private readonly List<SkyChange> _skyChanges = [];

    /// <summary>The clouds, or null when measured sunlight already includes them.</summary>
    internal Sky? Sky => sky;

    /// <summary>The skies an operator has asked for so far, which a checkpoint must carry.</summary>
    internal IReadOnlyList<SkyChange> SkyChanges => _skyChanges;

    internal long StartSeconds { get; private set; } = -1;
    internal long EndSeconds { get; private set; } = -1;
    internal float DeltaC { get; private set; }
    internal float SolarMultiplier { get; private set; } = 1;

    internal void Inject(long now) => Apply(now, WeatherAdjustment.HeatSpike);

    internal void Apply(long now, WeatherAdjustment adjustment)
    {
        if (adjustment == WeatherAdjustment.Clear)
        {
            StartSeconds = EndSeconds = -1;
            DeltaC = 0;
            SolarMultiplier = 1;
            return;
        }

        if (!adjustment.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(adjustment));
        }

        StartSeconds = now;
        EndSeconds = checked(now + adjustment.DurationSeconds);
        DeltaC = adjustment.DeltaC;
        SolarMultiplier = adjustment.SolarMultiplier;
    }

    internal void Restore(long start, long end, float deltaC = 8, float solarMultiplier = 1)
    {
        if (start == -1 && end == -1)
        {
            Apply(0, WeatherAdjustment.Clear);
            return;
        }

        if (start < 0 || end < start || !new WeatherAdjustment(deltaC, solarMultiplier, end - start).IsValid)
        {
            throw new InvalidDataException("Invalid interactive weather event in checkpoint.");
        }

        StartSeconds = start;
        EndSeconds = end;
        DeltaC = deltaC;
        SolarMultiplier = solarMultiplier;
    }

    internal void ChangeSky(SkyChange change)
    {
        (sky ?? throw new InvalidOperationException("This run's sunlight already includes its clouds.")).Change(change);
        _skyChanges.Add(change);
    }

    public float SunFraction(int home, long simTimeSeconds) => sky?.SunFraction(home, simTimeSeconds) ?? 1f;

    public WeatherSample Sample(long simTimeSeconds)
    {
        WeatherSample weather = baseline.Sample(simTimeSeconds);
        return simTimeSeconds >= StartSeconds && simTimeSeconds < EndSeconds
            ? new WeatherSample(weather.OutdoorC + DeltaC, weather.IrradianceWPerM2 * SolarMultiplier)
            : weather;
    }
}
