using Contracts;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Weather;

namespace Sim.Host;

/// <summary>The sky as the dashboard shows it. Percentages are of full sun, across the city's homes.</summary>
internal sealed record SkyStatus(string Kind, int LowPercent, int HighPercent, int AveragePercent, int Columns, byte[] Field);

/// <summary>Places a sky over the city map (decision 0082).</summary>
internal static class CitySky
{
    private const int Columns = 128;
    private const float CircuitKm = 1.5f;
    private const int SampledHomes = 400;

    internal static Sky Over(City city, ulong seed, IEnumerable<SkyChange>? changes = null, HomePlacement? placement = null)
    {
        if (placement is not null)
        {
            return new Sky(seed, placement.X, placement.Y, HomePlacement.MapKm, changes);
        }

        float[] x = new float[city.HomeCount];
        float[] y = new float[city.HomeCount];
        for (int circuit = 0; circuit < city.CircuitCount; circuit++)
        {
            RegionRange homes = city.CircuitRanges[circuit];
            for (int home = homes.Start; home < homes.End; home++)
            {
                (x[home], y[home]) = CityLayout.PositionOf(circuit, city.CircuitCount, home - homes.Start, homes.Count);
            }
        }

        return new Sky(seed, x, y, CityLayout.CircuitsAcross(city.CircuitCount) * CircuitKm, changes);
    }

    internal static SkyStatus Describe(Sky sky, long time)
    {
        float low = 1f, high = 0f;
        double sum = 0;
        int sampled = Math.Min(SampledHomes, sky.HomeCount);
        for (int index = 0; index < sampled; index++)
        {
            float sun = sky.SunFraction((int)((long)index * sky.HomeCount / sampled), time);
            low = Math.Min(low, sun);
            high = Math.Max(high, sun);
            sum += sun;
        }

        byte[] field = new byte[Columns * Columns];
        for (int index = 0; index < field.Length; index++)
        {
            field[index] = (byte)MathF.Round(255 * sky.SunFractionAt(
                ((index % Columns) + 0.5f) / Columns, ((index / Columns) + 0.5f) / Columns, time));
        }

        return new SkyStatus(sky.KindAt(time).ToString(), Percent(low), Percent(high), Percent(sum / sampled), Columns, field);
    }

    private static int Percent(double share) => (int)Math.Round(share * 100);
}
