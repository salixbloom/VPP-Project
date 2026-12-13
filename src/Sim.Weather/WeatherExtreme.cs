using Sim.Core.Engine;

namespace Sim.Weather;

/// <summary>The supported synthetic weather events.</summary>
public enum WeatherExtremeKind
{
    /// <summary>A week of sustained excess heat.</summary>
    HeatDome,

    /// <summary>A four-day drop in outdoor temperature.</summary>
    ArcticColdSnap,

    /// <summary>A week of reduced irradiance from wildfire smoke.</summary>
    WildfireSmokeWeek,
}

/// <summary>Applies one deterministic weather event over a baseline trace.</summary>
public sealed class WeatherExtreme : IWeatherSource
{
    private const long Day = 86_400;
    private const long TransitionSeconds = Day;
    private readonly IWeatherSource _baseline;
    private readonly float _temperatureDeltaC;
    private readonly float _irradianceReduction;

    /// <summary>Creates an event with its standard duration and a one-day ramp at each end.</summary>
    /// <param name="baseline">The weather source before the overlay.</param>
    /// <param name="kind">The extreme to apply.</param>
    /// <param name="startSeconds">The first simulated second of the event.</param>
    public WeatherExtreme(IWeatherSource baseline, WeatherExtremeKind kind, long startSeconds)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        _baseline = baseline;
        (long durationSeconds, _temperatureDeltaC, _irradianceReduction) = kind switch
        {
            WeatherExtremeKind.HeatDome => (7 * Day, 9f, 0f),
            WeatherExtremeKind.ArcticColdSnap => (4 * Day, -20f, 0f),
            WeatherExtremeKind.WildfireSmokeWeek => (7 * Day, 0f, 0.65f),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        StartSeconds = startSeconds;
        EndSeconds = checked(startSeconds + durationSeconds);
    }

    /// <summary>The inclusive start of the event on the simulation clock.</summary>
    public long StartSeconds { get; }

    /// <summary>The exclusive end of the event on the simulation clock.</summary>
    public long EndSeconds { get; }

    /// <inheritdoc />
    public WeatherSample Sample(long simTimeSeconds) => Apply(_baseline.Sample(simTimeSeconds), simTimeSeconds);

    /// <summary>Applies the event to a sample already taken at this simulation second.</summary>
    public WeatherSample Apply(WeatherSample baseline, long simTimeSeconds)
    {
        if (simTimeSeconds < StartSeconds || simTimeSeconds >= EndSeconds)
        {
            return baseline;
        }

        long edgeDistance = Math.Min(simTimeSeconds - StartSeconds, EndSeconds - simTimeSeconds);
        float strength = (float)Math.Min(edgeDistance, TransitionSeconds) / TransitionSeconds;
        return new WeatherSample(
            baseline.OutdoorC + (_temperatureDeltaC * strength),
            baseline.IrradianceWPerM2 * (1f - (_irradianceReduction * strength)));
    }
}
