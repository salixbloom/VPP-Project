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
