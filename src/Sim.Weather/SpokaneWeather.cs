using System.Globalization;

namespace Sim.Weather;

/// <summary>Loads the normalized KGEG and NSRDB CSV files produced by the Spokane data pipeline.</summary>
public static class SpokaneWeather
{
    /// <summary>Reads the two source files and maps their UTC timestamps onto the simulation clock.</summary>
    /// <param name="directory">Directory containing kgeg-temperature.csv and kgeg-irradiance.csv.</param>
    /// <param name="epoch">UTC instant corresponding to simulation second zero.</param>
    /// <returns>The historical weather trace.</returns>
    public static WeatherTrace Load(string directory, DateTimeOffset epoch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (epoch.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new ArgumentException("The simulation epoch must be on a whole second.", nameof(epoch));
        }

        long epochSeconds = epoch.ToUnixTimeSeconds();
        return new WeatherTrace(
            Read(Path.Combine(directory, "kgeg-temperature.csv"), "utc,outdoor_c", epochSeconds),
            Read(Path.Combine(directory, "kgeg-irradiance.csv"), "utc,ghi_w_per_m2", epochSeconds));
    }

    private static IEnumerable<WeatherObservation> Read(string path, string header, long epochSeconds)
    {
        using StreamReader reader = File.OpenText(path);
        if (reader.ReadLine() != header)
        {
            throw new FormatException($"{Path.GetFileName(path)} has an unexpected header.");
        }

        int lineNumber = 1;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            int comma = line.IndexOf(',', StringComparison.Ordinal);
            if (comma < 0 || !DateTimeOffset.TryParseExact(line.AsSpan(0, comma), "yyyy-MM-dd'T'HH:mm:ss'Z'",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset instant)
                || !float.TryParse(line.AsSpan(comma + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                || !float.IsFinite(value))
            {
                throw new FormatException($"{Path.GetFileName(path)} line {lineNumber} must contain a UTC timestamp and a finite value.");
            }

            yield return new WeatherObservation(instant.ToUnixTimeSeconds() - epochSeconds, value);
        }
    }
}
