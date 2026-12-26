namespace Sim.Core.Devices;

/// <summary>
/// How hot solar panels get, and what that costs them (decision 0095). A panel drifts toward the
/// temperature at which it sheds heat as fast as the sun adds it.
/// </summary>
public static class SolarPanelHeat
{
    /// <summary>The panel temperature its rating is quoted at, °C.</summary>
    public const float RatedAtC = 25f;

    /// <summary>
    /// How far above the air a panel settles, °C per W/m²: Sandia's module temperature model for glass panels
    /// mounted close to a roof (a = -2.98, b = -0.0471) in a 1 m/s breeze, plus 1 °C per 1000 W/m² for the cell.
    /// </summary>
    public const float RiseCPerWPerM2 = 0.0495f;

    /// <summary>The share of rated output lost per °C above <see cref="RatedAtC"/>: PVWatts' standard module.</summary>
    public const float LossPerC = 0.0047f;

    /// <summary>How long a panel takes to close about two thirds of the gap, in seconds. An assumption.</summary>
    public const float TimeConstantSeconds = 900f;

    /// <summary>The temperature a panel settles at in steady conditions, °C.</summary>
    /// <param name="outdoorC">Outdoor air temperature, °C.</param>
    /// <param name="irradianceWPerM2">Sunlight on the panel, W/m².</param>
    public static float SteadyC(float outdoorC, float irradianceWPerM2) =>
        outdoorC + (RiseCPerWPerM2 * irradianceWPerM2);

    /// <summary>A panel's temperature after a step of constant conditions, °C. Exact for any step length.</summary>
    /// <param name="panelC">Panel temperature at the start of the step, °C.</param>
    /// <param name="outdoorC">Outdoor air temperature, °C.</param>
    /// <param name="irradianceWPerM2">Sunlight on the panel, W/m².</param>
    /// <param name="seconds">Step length.</param>
    public static float Advance(float panelC, float outdoorC, float irradianceWPerM2, int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(irradianceWPerM2);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        double steady = SteadyC(outdoorC, irradianceWPerM2);
        return (float)(steady + ((panelC - steady) * Math.Exp(-seconds / (double)TimeConstantSeconds)));
    }

    /// <summary>Output as a share of rated: 1 at <see cref="RatedAtC"/>, less when hotter and slightly more when colder.</summary>
    /// <param name="panelC">Panel temperature, °C.</param>
    public static float OutputFactor(float panelC) => Math.Max(0f, 1f - (LossPerC * (panelC - RatedAtC)));
}
