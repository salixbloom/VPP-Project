using Sim.Core.Engine;
using Sim.Weather;

namespace Sim.Host;

internal sealed class ConstantWeather(float outdoorC, float irradianceWPerM2) : IWeatherSource
{
    public WeatherSample Sample(long simTimeSeconds) => new(outdoorC, irradianceWPerM2);
}

/// <summary>Weather that repeats every local day (decision 0080).</summary>
internal sealed class DailyWeather(DailyWeatherInput input, long epochLocalSeconds) : IWeatherSource
{
    private const double CoolestHour = 5;
    private const double HottestHour = 16;

    private readonly double[] _slopes = Slopes(input.Temperatures);

    internal DailyWeatherInput Input => input;

    public WeatherSample Sample(long simTimeSeconds)
    {
        // Held for a minute at a time, so homes are not re-forecast every second for no visible change.
        long minute = ((epochLocalSeconds + simTimeSeconds) % 86_400 + 86_400) % 86_400 / 60;
        double hour = minute / 60.0;
        double sun = hour > input.SunriseHour && hour < input.SunsetHour
            ? Math.Sin(Math.PI * (hour - input.SunriseHour) / (input.SunsetHour - input.SunriseHour))
            : 0;
        return new WeatherSample((float)(input.Temperatures.Length > 0
            ? TemperatureThroughPoints(hour, simTimeSeconds)
            : TemperatureBetweenExtremes(hour)), (float)(input.PeakIrradianceWPerM2 * sun));
    }

    private double TemperatureBetweenExtremes(double hour)
    {
        float low = input.LowC!.Value;
        double warmth = hour >= CoolestHour && hour < HottestHour
            ? (hour - CoolestHour) / (HottestHour - CoolestHour)
            : 1 - (((hour - HottestHour + 24) % 24) / (24 - HottestHour + CoolestHour));
        return low + ((input.HighC!.Value - low) * (1 - Math.Cos(Math.PI * warmth)) / 2);
    }

    private double TemperatureThroughPoints(double hour, long simTimeSeconds)
    {
        DailyTemperatureInput[] points = input.Temperatures;
        // A day that ends at another temperature than it began cannot repeat without a jump, so it holds instead.
        long firstDay = epochLocalSeconds / 86_400;
        if (points[0].OutdoorC != points[^1].OutdoorC && (epochLocalSeconds + simTimeSeconds) / 86_400 > firstDay)
        {
            return points[^1].OutdoorC;
        }

        int next = 1;
        while (points[next].Hour < hour)
        {
            next++;
        }

        // A cubic between each pair of points that never overshoots them (Fritsch and Carlson).
        (DailyTemperatureInput from, DailyTemperatureInput to) = (points[next - 1], points[next]);
        double span = to.Hour - from.Hour;
        double t = (hour - from.Hour) / span;
        double back = 1 - t;
        return (from.OutdoorC * (1 + (2 * t)) * back * back) + (to.OutdoorC * (3 - (2 * t)) * t * t)
            + (span * t * back * ((_slopes[next - 1] * back) - (_slopes[next] * t)));
    }

    private static double[] Slopes(DailyTemperatureInput[] points)
    {
        if (points.Length == 0)
        {
            return [];
        }

        double[] between = [.. points.Zip(points.Skip(1), (from, to) =>
            ((double)to.OutdoorC - from.OutdoorC) / (to.Hour - from.Hour))];
        double[] slopes = new double[points.Length];
        slopes[0] = between[0];
        slopes[^1] = between[^1];
        for (int point = 1; point < between.Length; point++)
        {
            // Level at a peak or a trough, and otherwise the harmonic mean, which cannot overshoot.
            (double before, double after) = (between[point - 1], between[point]);
            slopes[point] = before * after <= 0 ? 0 : 2 * before * after / (before + after);
        }

        return slopes;
    }
}

/// <summary>Baseline weather with the scripted extremes that have started applied in order.</summary>
internal sealed class WeatherTimeline(IWeatherSource baseline, WeatherOverride[] config) : IWeatherSource
{
    private readonly WeatherExtreme[] _events = config.Select(item =>
        new WeatherExtreme(baseline, item.Kind, item.AtSeconds)).ToArray();

    public WeatherSample Sample(long simTimeSeconds)
    {
        WeatherSample weather = baseline.Sample(simTimeSeconds);
        foreach (WeatherExtreme item in _events)
        {
            if (item.StartSeconds > simTimeSeconds)
            {
                break;
            }

            weather = item.Apply(weather, simTimeSeconds);
        }

        return weather;
    }
}
