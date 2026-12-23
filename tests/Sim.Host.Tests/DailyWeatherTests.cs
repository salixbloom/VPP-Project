using Shouldly;
using Sim.Core.Engine;
using Xunit;

namespace Sim.Host.Tests;

/// <summary>The repeating day used by the full-day scenarios (decision 0080).</summary>
[Trait("Category", "Unit")]
public sealed class DailyWeatherTests
{
    private const int Hour = 3600;

    [Fact]
    public void Day_is_coolest_before_dawn_hottest_mid_afternoon_and_dark_at_night()
    {
        DailyWeather weather = new(new DailyWeatherInput { LowC = 10, HighC = 30, PeakIrradianceWPerM2 = 800 }, 0);

        weather.Sample(5 * Hour).OutdoorC.ShouldBe(10, 0.001f);
        weather.Sample(16 * Hour).OutdoorC.ShouldBe(30, 0.001f);
        weather.Sample(12 * Hour).IrradianceWPerM2.ShouldBe(800, 0.001f);
        weather.Sample(3 * Hour).IrradianceWPerM2.ShouldBe(0);
        weather.Sample(22 * Hour).IrradianceWPerM2.ShouldBe(0);
        weather.Sample(29 * Hour).ShouldBe(weather.Sample(5 * Hour));
        for (int minute = 0; minute < 24 * 60; minute++)
        {
            WeatherSample now = weather.Sample(minute * 60);
            WeatherSample next = weather.Sample((minute + 1) * 60);
            now.OutdoorC.ShouldBeInRange(10, 30);
            Math.Abs(next.OutdoorC - now.OutdoorC).ShouldBeLessThan(0.1f);
        }
    }

    [Theory]
    [InlineData("summer", 15)]
    [InlineData("winter", -7)]
    public void Checked_in_day_scenarios_start_at_five_in_the_morning(string season, float expectedC)
    {
        string directory = Path.Combine(RepositoryRoot(), "scenarios");
        ScenarioDefinition scenario = ScenarioFile.Read(Path.Combine(directory, $"dashboard-{season}-day-1k.json")).Build(directory);

        (((scenario.ScheduleOffsetSeconds % 86_400) + 86_400) % 86_400).ShouldBe(5 * Hour);
        scenario.LocalStart.TimeOfDay.ShouldBe(TimeSpan.FromHours(5));
        scenario.BaselineWeather.Sample(0).OutdoorC.ShouldBe(expectedC, 0.001f);
        scenario.File.DurationSeconds.ShouldBe(86_400);
    }

    [Theory]
    [InlineData("""{"lowC":20,"highC":10}""")]
    [InlineData("""{"lowC":10,"highC":20,"peakIrradianceWPerM2":-1}""")]
    [InlineData("""{"lowC":10,"highC":20,"sunriseHour":19,"sunsetHour":18}""")]
    [InlineData("""{"lowC":10,"highC":20},"outdoorC":5""")]
    public void Invalid_daily_weather_is_rejected(string daily)
    {
        string path = Path.GetTempFileName();
        try
        {
            string weather = $$"""{"daily":{{daily}}}""";
            File.WriteAllText(path, $$"""{"startUtc":"2024-01-01T00:00:00Z","durationSeconds":60,"weather":{{weather}}}""");

            Should.Throw<InvalidDataException>(() => ScenarioFile.Read(path)).Message.ShouldContain("weather.daily");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Daily_weather_is_part_of_the_checkpoint_identity()
    {
        // Same conditions at the start, different later.
        Identity(30).ShouldNotBe(Identity(31));
        Identity(30).ShouldBe(Identity(30));

        static byte[] Identity(float highC) => new ScenarioFile
        {
            StartUtc = "2024-01-01T05:00:00Z",
            DurationSeconds = 60,
            UtcOffsetSeconds = 0,
            Weather = new WeatherInput { Daily = new DailyWeatherInput { LowC = 10, HighC = highC } },
        }.Build(".").WorldIdentity();
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SpokaneVpp.sln")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }
}
