namespace Sim.Core.Thermal;

/// <summary>
/// How an air-source heat pump's efficiency and capacity vary with outdoor temperature -
/// <c>PLAN.md</c> 1.3's "efficiency (COP) falls and capacity shrinks with outdoor temperature".
/// <para>
/// Both effects come from the same cause and both matter, for different reasons. <b>COP</b> falling
/// is why a cold snap costs more energy per degree of comfort. <b>Capacity</b> shrinking is why a
/// heat pump can stop keeping up entirely, which is the condition backup resistance heat exists
/// for - and that is a far bigger deal for a VPP than the efficiency loss, because backup heat is
/// a 10 kW resistive load switching on across a whole city at the same outdoor temperature. A model
/// with COP derate but no capacity derate would miss the peak that actually threatens the grid.
/// </para>
/// <para>
/// <b>Both are linear in outdoor temperature between the two AHRI rating points</b>, 8.33 °C
/// (47 °F) and -8.33 °C (17 °F), extrapolated outside them and clamped. Linear is a real
/// simplification - manufacturer data is mildly convex, and defrost cycles put a dip near 0 °C that
/// this does not reproduce - but the rating points are the two numbers actually published for every
/// unit sold, so a linear fit between them is calibratable from public data, which a more elaborate
/// curve with invented coefficients would not be. 1.13 is what checks the consequences against real
/// load shapes.
/// </para>
/// </summary>
public static class HeatPumpPerformance
{
    /// <summary>High AHRI heating rating point, 47 °F in °C.</summary>
    public const float HighRatingC = 8.33f;

    /// <summary>Low AHRI heating rating point, 17 °F in °C.</summary>
    public const float LowRatingC = -8.33f;

    /// <summary>
    /// Floor on COP. At 1.0 a heat pump is no better than a resistance element, and below it the
    /// control logic should have handed over to backup anyway; clamping stops a steep extrapolation
    /// from producing a physically absurd COP below 1 or, worse, a negative one.
    /// </summary>
    public const float MinimumCop = 1.0f;

    /// <summary>
    /// Ceiling on COP, to stop extrapolation to mild outdoor temperatures producing a number no
    /// real unit achieves. Roughly the best seasonal COP of a current cold-climate unit.
    /// </summary>
    public const float MaximumCop = 6.0f;

    /// <summary>
    /// Coefficient of performance at a given outdoor temperature: heat delivered per unit of
    /// electricity.
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="copAtHighRating">COP at <see cref="HighRatingC"/>; typically 3.2-4.0.</param>
    /// <param name="copAtLowRating">COP at <see cref="LowRatingC"/>; typically 1.8-2.5.</param>
    /// <returns>COP, clamped to <c>[<see cref="MinimumCop"/>, <see cref="MaximumCop"/>]</c>.</returns>
    public static float Cop(float outdoorC, float copAtHighRating, float copAtLowRating)
    {
        float cop = Interpolate(outdoorC, copAtHighRating, copAtLowRating);
        return Math.Clamp(cop, MinimumCop, MaximumCop);
    }

    /// <summary>
    /// Heating capacity at a given outdoor temperature, as a fraction of nameplate capacity at
    /// <see cref="HighRatingC"/>.
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="fractionAtLowRating">
    /// Capacity at <see cref="LowRatingC"/> as a fraction of nameplate; typically 0.55-0.75 for a
    /// single-speed unit, higher for a cold-climate inverter unit.
    /// </param>
    /// <returns>
    /// A fraction clamped to <c>[0, 1.2]</c>. Zero is meaningful: an extrapolation far below the
    /// low rating point says the compressor delivers nothing, which is one of the two conditions
    /// backup heat covers. The 1.2 ceiling allows the real capacity gain in mild weather without
    /// letting a steep slope run away.
    /// </returns>
    public static float CapacityFraction(float outdoorC, float fractionAtLowRating)
    {
        float fraction = Interpolate(outdoorC, high: 1.0f, low: fractionAtLowRating);
        return Math.Clamp(fraction, 0.0f, 1.2f);
    }

    /// <summary>
    /// Linear interpolation in outdoor temperature between the two AHRI rating points, extended
    /// outside them.
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="high">Value at <see cref="HighRatingC"/>.</param>
    /// <param name="low">Value at <see cref="LowRatingC"/>.</param>
    /// <returns>The interpolated value, unclamped.</returns>
    private static float Interpolate(float outdoorC, float high, float low)
    {
        // (outdoorC - LowRatingC) / (HighRatingC - LowRatingC) is 0 at the low point and 1 at the
        // high one. The denominator is a non-zero constant, so no guard is needed.
        float position = (outdoorC - LowRatingC) / (HighRatingC - LowRatingC);
        return low + (position * (high - low));
    }
}
