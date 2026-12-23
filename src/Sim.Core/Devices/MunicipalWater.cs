namespace Sim.Core.Devices;

/// <summary>
/// Temperature of the water arriving from the city main (decision 0080), and what it does to the
/// heat a household's hot water takes from the tank.
/// </summary>
public static class MunicipalWater
{
    private const float FreezingAirC = -15.0f;
    private const float MildAirC = 10.0f;
    private const float HotAirC = 35.0f;
    private const float ColdestC = 30.0f / 9.0f;   // 38 °F
    private const float MildC = 115.0f / 9.0f;     // 55 °F
    private const float WarmestC = 25.0f;          // 77 °F

    /// <summary>
    /// Incoming water temperature: 3.3 °C (38 °F) at −15 °C outdoors or colder, 12.8 °C (55 °F) at
    /// 10 °C, and 25 °C (77 °F) at 35 °C or hotter, on straight lines between. A real main lags the
    /// weather by weeks; following the air directly avoids another state value.
    /// </summary>
    /// <param name="outdoorC">Outdoor air temperature, °C.</param>
    public static float TemperatureC(float outdoorC) => outdoorC <= MildAirC
        ? Between(outdoorC, FreezingAirC, ColdestC, MildAirC, MildC)
        : Between(outdoorC, MildAirC, MildC, HotAirC, WarmestC);

    /// <summary>
    /// Heat needed per unit of hot water, relative to mild weather. Household hot-water use is
    /// given as heat at 12.8 °C incoming water, so this scales it without simulating litres.
    /// </summary>
    /// <param name="outdoorC">Outdoor air temperature, °C.</param>
    /// <param name="tankSetpointC">The tank's target temperature, °C.</param>
    public static double DrawFactor(float outdoorC, float tankSetpointC) =>
        (tankSetpointC - (double)TemperatureC(outdoorC)) / (tankSetpointC - (double)MildC);

    private static float Between(float x, float x0, float y0, float x1, float y1) =>
        y0 + ((y1 - y0) * Math.Clamp((x - x0) / (x1 - x0), 0f, 1f));
}
