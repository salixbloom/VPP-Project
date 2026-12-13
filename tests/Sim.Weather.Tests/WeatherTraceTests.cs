using CsCheck;
using Shouldly;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Weather.Tests;

public sealed class WeatherTraceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Independent_source_times_survive_loading_and_interpolate_analytically()
    {
        DirectoryInfo input = Directory.CreateTempSubdirectory("spokane-weather-");
        try
        {
            WriteCsv(input, """
                utc,outdoor_c
                2021-01-01T00:00:00Z,-4
                2021-01-01T00:30:00Z,2
                2021-01-01T02:00:00Z,8
                """, """
                utc,ghi_w_per_m2
                2021-01-01T00:00:00Z,0
                2021-01-01T01:00:00Z,100
                2021-01-01T02:00:00Z,40
                """);
            DateTimeOffset epoch = new(2021, 1, 1, 0, 30, 0, TimeSpan.Zero);
            WeatherTrace weather = SpokaneWeather.Load(input.FullName, epoch);

            weather.StartSeconds.ShouldBe(-1800);
            weather.EndSeconds.ShouldBe(5400);
            weather.Sample(-1800).ShouldBe(new WeatherSample(-4f, 0f));
            weather.Sample(0).ShouldBe(new WeatherSample(2f, 50f));
            weather.Sample(1800).ShouldBe(new WeatherSample(4f, 100f));
            weather.Sample(3600).ShouldBe(new WeatherSample(6f, 70f));
            weather.Sample(5400).ShouldBe(new WeatherSample(8f, 40f));
            Should.Throw<ArgumentOutOfRangeException>(() => weather.Sample(-1801));
            Should.Throw<ArgumentOutOfRangeException>(() => weather.Sample(5401));
        }
        finally
        {
            RemoveCsv(input);
        }
    }

    [Theory]
    [InlineData("utc,temp\n2021-01-01T00:00:00Z,5", "unexpected header")]
    [InlineData("utc,outdoor_c\n2021-01-01T00:00:00,5", "UTC timestamp")]
    [InlineData("utc,outdoor_c\n2021-01-01T00:00:00Z,NaN", "finite value")]
    [InlineData("utc,outdoor_c\n2021-01-01T00:00:00Z,3,5", "finite value")]
    [Trait("Category", "Unit")]
    public void Malformed_normalized_input_fails_with_source_context(string badFile, string error)
    {
        DirectoryInfo input = Directory.CreateTempSubdirectory("spokane-weather-");
        try
        {
            WriteCsv(input, badFile, "utc,ghi_w_per_m2\n2021-01-01T00:00:00Z,0");
            Should.Throw<FormatException>(() => SpokaneWeather.Load(input.FullName, DateTimeOffset.UnixEpoch))
                .Message.ShouldContain(error);
        }
        finally
        {
            RemoveCsv(input);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_rejects_invalid_domains_and_keeps_an_owned_copy()
    {
        WeatherObservation[] samples = [new(0, 15f), new(100, 30f)];
        WeatherTrace weather = new(samples, samples);
        samples[0] = new(0, 999f);
        weather.Sample(0).ShouldBe(new WeatherSample(15f, 15f));

        Should.Throw<ArgumentException>(() => new WeatherTrace([], samples));
        Should.Throw<ArgumentException>(() => new WeatherTrace([new(0, 5f), new(0, 6f)], samples));
        Should.Throw<ArgumentException>(() => new WeatherTrace([new(0, float.NaN)], samples));
        Should.Throw<ArgumentException>(() => new WeatherTrace(samples, [new(0, -1f)]));
        Should.Throw<ArgumentException>(() => new WeatherTrace(samples, [new(101, 0f)]));
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Interpolation_reproduces_knots_and_stays_inside_adjacent_measurements()
    {
        WeatherGenerators.Trace.Sample(input =>
        {
            WeatherTrace weather = new(
                input.Select(row => new WeatherObservation(row.Seconds, row.Sample.OutdoorC)),
                input.Select(row => new WeatherObservation(row.Seconds, row.Sample.IrradianceWPerM2)));
            foreach ((long seconds, WeatherSample sample) in input)
            {
                weather.Sample(seconds).ShouldBe(sample);
            }

            for (int i = 1; i < input.Length; i++)
            {
                (long left, WeatherSample a) = input[i - 1];
                (long right, WeatherSample b) = input[i];
                WeatherSample point = weather.Sample(left + ((right - left) / 2));
                point.OutdoorC.ShouldBeInRange(Math.Min(a.OutdoorC, b.OutdoorC), Math.Max(a.OutdoorC, b.OutdoorC));
                point.IrradianceWPerM2.ShouldBeInRange(
                    Math.Min(a.IrradianceWPerM2, b.IrradianceWPerM2),
                    Math.Max(a.IrradianceWPerM2, b.IrradianceWPerM2));
            }
        }, iter: 1200, seed: new PCG(1u, 0xA61CEUL).ToString());
    }

    private static void WriteCsv(DirectoryInfo input, string temperature, string solar)
    {
        File.WriteAllText(Path.Combine(input.FullName, "kgeg-temperature.csv"), temperature);
        File.WriteAllText(Path.Combine(input.FullName, "kgeg-irradiance.csv"), solar);
    }

    private static void RemoveCsv(DirectoryInfo input)
    {
        File.Delete(Path.Combine(input.FullName, "kgeg-temperature.csv"));
        File.Delete(Path.Combine(input.FullName, "kgeg-irradiance.csv"));
        input.Delete();
    }
}
