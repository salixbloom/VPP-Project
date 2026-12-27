namespace Sim.Core.Devices;

/// <summary>
/// Household lighting by time of day (decision 0080): a morning spike, little at midday, a rise
/// through the afternoon to a 21:00 peak, and night lights only from 01:00.
/// </summary>
public static class Lighting
{
    /// <summary>
    /// Mean daily energy, kWh: 654 kWh a year per US household in EIA's 2020 Residential Energy
    /// Consumption Survey. The shape below is synthetic; only its total is measured.
    /// </summary>
    public const double DailyKwh = 654.0 / 365.0;

    /// <summary>Largest shift of one home's day either way, seconds, so homes do not switch in unison.</summary>
    public const int MaxShiftSeconds = 45 * 60;

    private const int SecondsPerDay = 86_400;

    /// <summary>Level relative to the evening peak that stays on overnight or while nobody is home.</summary>
    private const double NightLevel = 0.06;

    // Hour of day and level relative to the 21:00 peak, joined by straight lines.
    private static readonly (double Hour, double Level)[] Shape =
    [
        (0.0, 0.30), (1.0, NightLevel), (5.0, NightLevel), (6.75, 0.60), (7.5, 0.60), (9.5, 0.20),
        (12.0, 0.10), (14.0, 0.12), (17.0, 0.40), (19.0, 0.75), (21.0, 1.00), (22.5, 0.70), (24.0, 0.30),
    ];

    /// <summary>Peak draw, kW, for a home lit all day by the shape.</summary>
    public static float PeakKw { get; } = (float)(DailyKwh / PeakEquivalentHours());

    /// <summary>Lighting draw, kW, never negative.</summary>
    /// <param name="localSecondOfDay">Local second of day in <c>[0, 86400)</c>.</param>
    /// <param name="shiftSeconds">How much later than average this home's day runs.</param>
    /// <param name="occupied">Whether anyone is home. An empty home keeps only its night lights on.</param>
    public static float PowerKw(int localSecondOfDay, int shiftSeconds, bool occupied)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(localSecondOfDay);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(localSecondOfDay, SecondsPerDay);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Math.Abs((long)shiftSeconds), SecondsPerDay);

        return (float)(PeakKw * (occupied ? LevelAt((localSecondOfDay - shiftSeconds + (2 * SecondsPerDay)) % SecondsPerDay / 3600.0) : NightLevel));
    }

    private static double LevelAt(double hour)
    {
        int next = 1;
        while (Shape[next].Hour < hour)
        {
            next++;
        }

        (double fromHour, double from) = Shape[next - 1];
        (double toHour, double to) = Shape[next];
        return from + ((to - from) * (hour - fromHour) / (toHour - fromHour));
    }

    private static double PeakEquivalentHours()
    {
        double hours = 0;
        for (int index = 1; index < Shape.Length; index++)
        {
            hours += (Shape[index].Hour - Shape[index - 1].Hour) * (Shape[index].Level + Shape[index - 1].Level) / 2;
        }

        return hours;
    }
}
