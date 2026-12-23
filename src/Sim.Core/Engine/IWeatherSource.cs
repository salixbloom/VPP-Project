namespace Sim.Core.Engine;

/// <summary>Citywide outdoor conditions at a simulated second.</summary>
/// <param name="OutdoorC">Outdoor air temperature in degrees Celsius.</param>
/// <param name="IrradianceWPerM2">Irradiance input to the solar model, in W/m².</param>
public readonly record struct WeatherSample(float OutdoorC, float IrradianceWPerM2);

/// <summary>Supplies deterministic weather on the engine's simulation clock.</summary>
public interface IWeatherSource
{
    /// <summary>Returns the conditions at the given second since the scenario's fixed epoch.</summary>
    /// <param name="simTimeSeconds">The simulated second to sample.</param>
    /// <returns>The conditions at that instant.</returns>
    WeatherSample Sample(long simTimeSeconds);
}

/// <summary>
/// Weather whose sunlight differs from home to home. An <see cref="IEventWeatherSource"/> that also
/// implements this must report every second at which any home's share may change.
/// </summary>
public interface ILocalSunlight
{
    /// <summary>The share of the citywide irradiance reaching one home, 0 to 1. Called from several threads.</summary>
    /// <param name="home">The home's ordinal in the city.</param>
    /// <param name="simTimeSeconds">The simulated second.</param>
    float SunFraction(int home, long simTimeSeconds);
}

/// <summary>Weather that guarantees a constant sample until its next reported change.</summary>
public interface IEventWeatherSource : IWeatherSource
{
    /// <summary>
    /// Returns the first second after this one at which the sample may differ, or
    /// <see cref="long.MaxValue"/> when it remains constant. The interval excludes that second.
    /// </summary>
    long NextChangeAfter(long simTimeSeconds);
}
