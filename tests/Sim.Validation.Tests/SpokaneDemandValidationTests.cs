using System.Globalization;
using System.Text;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Sim.Weather;
using Xunit;

namespace Sim.Validation.Tests;

public sealed class SpokaneDemandValidationTests
{
    private const int SecondsPerHour = 3600;
    private const int WarmupHours = 72;

    [Theory]
    [InlineData("2021-06", 2021, 6, 7, -7, 720, 384)]
    [InlineData("2024-01", 2024, 1, 8, -8, 744, 384)]
    [InlineData("annual-2021", 2021, 1, 0, -8, 8760, 192)]
    [Trait("Category", "Validation")]
    public void Produces_a_weather_matched_one_second_reference_profile(string name, int year,
        int month, int utcHour, int localOffsetHours, int hours, int homes)
    {
        string cache = RequiredPath("VPP_VALIDATION_CACHE");
        string output = RequiredPath("VPP_VALIDATION_OUTPUT");
        string package = Path.Combine(cache, "spokane-city");
        City city = CityFile.ReadFile(Path.Combine(package, "spokane.city"));
        if (city.Thermostats.IsEmpty)
        {
            throw new InvalidDataException("Regenerate the Spokane city with scripts/validate-spokane.sh to include donor thermostats.");
        }

        SpokaneCohort[] cohorts = SpokaneCohort.Sample(city, Path.Combine(package, "homes.csv"), homes);
        DateTimeOffset start = new(year, month, 1, utcHour, 0, 0, TimeSpan.Zero);
        DateTimeOffset epoch = start.AddHours(-WarmupHours);
        WeatherTrace weather = SpokaneWeather.Load(Path.Combine(cache, "validation", $"weather-{year}"), epoch);
        int length = checked((WarmupHours + hours) * SecondsPerHour);
        if (weather.StartSeconds > 0 || weather.EndSeconds < length - 1)
        {
            throw new InvalidDataException($"Weather does not cover the warm-up and {name} comparison interval.");
        }

        CancellationToken cancellation = TestContext.Current.CancellationToken;
        // Reuse the exact one-second interpolated weather across independent cohorts.
        WeatherSample[] samples = new WeatherSample[length];
        for (int index = 0; index < length; index++)
        {
            samples[index] = weather.Sample(index);
        }

        WeatherSeries source = new(samples);
        double[][] net = new double[cohorts.Length][];
        double[][] imports = new double[cohorts.Length][];
        Parallel.For(0, cohorts.Length, new ParallelOptions
        {
            CancellationToken = cancellation,
            MaxDegreeOfParallelism = 6,
        }, cohortIndex =>
        {
            (net[cohortIndex], imports[cohortIndex]) = Simulate(cohorts[cohortIndex], source,
                (localOffsetHours + utcHour) * SecondsPerHour, epoch.DayOfWeek, hours, cancellation);
        });

        Directory.CreateDirectory(output);
        using StreamWriter report = new(Path.Combine(output, $"{name}.csv"), append: false, Encoding.UTF8);
        report.NewLine = "\n";
        report.WriteLine("utc_start,simulated_demand_kw,household_import_kwh");
        for (int hour = 0; hour < hours; hour++)
        {
            double kw = 0;
            double draw = 0;
            for (int cohort = 0; cohort < cohorts.Length; cohort++)
            {
                kw += net[cohort][hour];
                draw += imports[cohort][hour];
            }

            if (!double.IsFinite(kw) || !double.IsFinite(draw))
            {
                throw new InvalidDataException($"{name} produced invalid load at hour {hour}.");
            }

            report.WriteLine(FormattableString.Invariant(
                $"{start.AddHours(hour):yyyy-MM-dd'T'HH:mm:ss'Z'},{kw:R},{draw / city.HomeCount:R}"));
        }
    }

    private static (double[] Net, double[] Import) Simulate(SpokaneCohort cohort, IWeatherSource weather,
        int offset, DayOfWeek epochDayUtc, int hours, CancellationToken cancellation)
    {
        SimState state = new(cohort.City);
        ReferenceEngine engine = new(state, seed: 1, utcOffsetSeconds: offset, weather: weather, epochDayUtc: epochDayUtc);
        double[] net = new double[hours];
        double[] imports = new double[hours];
        for (int hour = -WarmupHours; hour < hours; hour++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (hour < 0)
            {
                engine.Run(SecondsPerHour);
                continue;
            }

            double kwSeconds = 0;
            double importKwSeconds = 0;
            for (int second = 0; second < SecondsPerHour; second++)
            {
                engine.Step();
                ReadOnlySpan<float> load = state.HomeNetKw;
                for (int home = 0; home < load.Length; home++)
                {
                    double kw = load[home] * cohort.Weights[home];
                    kwSeconds += kw;
                    importKwSeconds += Math.Max(kw, 0);
                }
            }

            net[hour] = kwSeconds / SecondsPerHour;
            imports[hour] = importKwSeconds / SecondsPerHour;
        }

        return (net, imports);
    }

    private static string RequiredPath(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"{name} is required. Run scripts/validate-demand.sh.");

    private sealed class WeatherSeries(WeatherSample[] samples) : IWeatherSource
    {
        public WeatherSample Sample(long simTimeSeconds) => samples[(int)simTimeSeconds];
    }
}
