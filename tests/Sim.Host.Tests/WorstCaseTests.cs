using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Xunit;

namespace Sim.Host.Tests;

/// <summary>The record hot day with a limited grid and panels that heat up (decision 0095).</summary>
public sealed class WorstCaseTests
{
    private const int Hour = 3600;

    [Fact]
    [Trait("Category", "Analytical")]
    public void Day_passes_through_the_requested_temperatures()
    {
        IWeatherSource weather = WorstCase().BaselineWeather;

        Fahrenheit(0).ShouldBe(77, 0.01);
        Fahrenheit(12).ShouldBe(100, 0.01);
        Fahrenheit(16).ShouldBe(111, 0.01);
        Fahrenheit(24).ShouldBe(87, 0.01);
        Enumerable.Range(0, 1440).Max(minute => weather.Sample(minute * 60).IrradianceWPerM2).ShouldBe(900, 0.1f);

        double Fahrenheit(int hour) => (weather.Sample(hour * Hour).OutdoorC * 1.8) + 32;
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Temperature_only_rises_until_four_and_only_falls_after()
    {
        IWeatherSource weather = WorstCase().BaselineWeather;
        for (int minute = 0; minute < 1440; minute++)
        {
            float change = weather.Sample((minute + 1) * 60).OutdoorC - weather.Sample(minute * 60).OutdoorC;
            Math.Abs(change).ShouldBeLessThan(0.1f);
            (minute < 16 * 60 ? change : -change).ShouldBeGreaterThan(0f, $"minute {minute}");
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Grid_supplies_two_and_a_half_kilowatts_per_home_at_every_level()
    {
        ScenarioDefinition scenario = WorstCase();

        scenario.LocalStart.TimeOfDay.ShouldBe(TimeSpan.Zero);
        scenario.Ratings.ShouldNotBeNull();
        scenario.Ratings.Substations.ToArray().Sum().ShouldBe(scenario.City.HomeCount * 2.5f);
        scenario.Ratings.Circuits.ToArray().Sum().ShouldBe(scenario.City.HomeCount * 2.5f);
        scenario.Ratings.Transformers.ToArray().Sum().ShouldBe(scenario.City.HomeCount * 2.5f);
        scenario.Ratings.Transformers[0].ShouldBe(scenario.City.TransformerRanges[0].Count * 2.5f);
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("eventDriven")]
    [Trait("Category", "Determinism")]
    public async Task Panel_heat_survives_a_checkpoint(string engine)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("vpp-worst-case-");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            CityRun run = Load("run", null);
            string checkpoint = Path.Combine(directory.FullName, "heat.bin");
            await Advance(run, 120);
            run.SaveCheckpoint(checkpoint);
            CityRun restored = Load("restored", "heat.bin");
            await Advance(run, 60);
            await Advance(restored, 60);

            float[] heat = Panels(run);
            heat.ShouldAllBe(panel => panel > 41f);
            Panels(restored).ShouldBe(heat);
            restored.State.HomeNetKw.ToArray().ShouldBe(run.State.HomeNetKw.ToArray());

            CityRun Load(string name, string? restore)
            {
                string snapshots = restore is null ? "" : ""","snapshots":{"restorePath":"heat.bin"}""";
                string path = Path.Combine(directory.FullName, name + ".json");
                File.WriteAllText(path, $$$"""
                    {"startUtc":"2021-06-29T19:00:00Z","durationSeconds":600,"engine":"{{{engine}}}","solarPanelsHeat":true,
                    "syntheticCity":{"homeCount":4,"circuitCount":1,"transformersPerCircuit":1,"homesPerTransformer":4,"adoption":{"solarPv":1}},
                    "weather":{"outdoorC":40,"irradianceWPerM2":900}{{{snapshots}}}}
                    """);
                return CityRun.LoadScenario(path, new PublishLag(new FakeTimeProvider()));
            }

            async Task Advance(CityRun city, int seconds)
            {
                for (int second = 0; second < seconds; second++)
                {
                    await city.StepAndPublishAsync((_, _) => Task.CompletedTask, null, null, ct);
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static float[] Panels(CityRun run) =>
            run.State.Devices.ToArray().Single(device => device.Kind == DeviceKind.SolarPv).TemperatureC.ToArray();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Panel_heat_and_temperatures_are_part_of_the_checkpoint_identity()
    {
        Identity(true, 20).ShouldNotBe(Identity(false, 20));
        Identity(true, 20).ShouldNotBe(Identity(true, 21));
        Identity(true, 20).ShouldBe(Identity(true, 20));

        static byte[] Identity(bool heat, float noon) => new ScenarioFile
        {
            StartUtc = "2024-01-01T00:00:00Z",
            DurationSeconds = 60,
            UtcOffsetSeconds = 0,
            SolarPanelsHeat = heat,
            Weather = new WeatherInput
            {
                Daily = new DailyWeatherInput { Temperatures = [Point(0, 10), Point(12, noon), Point(24, 10)] },
            },
        }.Build(".").WorldIdentity();
    }

    [Theory]
    [InlineData("""{"hour":0,"outdoorC":10}""")]
    [InlineData("""{"hour":1,"outdoorC":10},{"hour":24,"outdoorC":10}""")]
    [InlineData("""{"hour":0,"outdoorC":10},{"hour":12,"outdoorC":10}""")]
    [InlineData("""{"hour":0,"outdoorC":10},{"hour":9,"outdoorC":10},{"hour":9,"outdoorC":11},{"hour":24,"outdoorC":10}""")]
    [InlineData("""{"hour":0,"outdoorC":10},{"hour":24,"outdoorC":10}],"lowC":5,"highC":9,"temperatures":[{"hour":0,"outdoorC":10}""")]
    [Trait("Category", "Unit")]
    public void Invalid_temperatures_are_rejected(string points) =>
        Rejected("\"weather\":{\"daily\":{\"temperatures\":[" + points + "]}}").ShouldContain("weather.daily");

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [Trait("Category", "Unit")]
    public void Invalid_grid_limits_are_rejected(string limit) =>
        Rejected("\"syntheticCity\":{\"gridKwPerHome\":" + limit + "}").ShouldContain("gridKwPerHome");

    [Fact]
    [Trait("Category", "Unit")]
    public void The_notice_to_the_vpp_matches_the_grid_limit_and_covers_the_day()
    {
        ScenarioDefinition scenario = WorstCase();
        scenario.City.HomeCount.ShouldBe(15_000);
        scenario.File.PowerCuts.ShouldBeTrue();
        using JsonDocument notice = JsonDocument.Parse(File.ReadAllText(Path.Combine(Scenarios(), "worst-case-notice.json")));
        notice.RootElement.GetProperty("gridKwPerHome").GetSingle().ShouldBe(scenario.File.SyntheticCity!.GridKwPerHome!.Value);
        notice.RootElement.GetProperty("expectedKwPerHome").GetArrayLength().ShouldBe(24);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Every_device_reports_as_the_run_ends_so_a_call_that_ends_with_it_can_be_settled()
    {
        string path = Path.GetTempFileName();
        try
        {
            // Regular reports come every 60 seconds, so none falls on second 100.
            await File.WriteAllTextAsync(path, """
                {"startUtc":"2021-06-29T19:00:00Z","durationSeconds":100,
                "syntheticCity":{"homeCount":12,"circuitCount":2,"transformersPerCircuit":2,"homesPerTransformer":3,"adoption":{"battery":1}},
                "weather":{"outdoorC":20}}
                """, TestContext.Current.CancellationToken);
            CityRun run = CityRun.LoadScenario(path, new PublishLag(new FakeTimeProvider()));
            Dictionary<uint, long> last = [];
            int beforeTheEnd = 0;
            while (!run.Finished)
            {
                await run.StepAndPublishAsync((_, _) => Task.CompletedTask, (batch, _) =>
                {
                    foreach (Contracts.V1.DeviceReading reading in batch.Readings)
                    {
                        last[reading.DeviceId] = reading.SimTimeSeconds;
                    }
                }, null, TestContext.Current.CancellationToken);
                beforeTheEnd = run.State.SimTimeSeconds == 99 ? last.Values.Count(time => time == 99) : beforeTheEnd;
            }

            last.Count.ShouldBe(run.State.City.Devices.Sum(table => table.Count));
            last.Values.ShouldAllBe(time => time == 100);
            beforeTheEnd.ShouldBeLessThan(last.Count, "only the end is reported in full");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("eventDriven")]
    [Trait("Category", "Determinism")]
    public async Task Power_cuts_survive_a_checkpoint(string engine)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("vpp-power-cuts-");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            CityRun run = Load("run", null);
            await Advance(run, 400);
            run.HomesOut.ShouldBeGreaterThan(0);
            run.SaveCheckpoint(Path.Combine(directory.FullName, "cuts.bin"));
            CityRun restored = Load("restored", "cuts.bin");
            restored.HomesOut.ShouldBe(run.HomesOut);
            await Advance(run, 3700);
            await Advance(restored, 3700);
            restored.HomesOut.ShouldBe(run.HomesOut);
            restored.State.HomeNetKw.ToArray().ShouldBe(run.State.HomeNetKw.ToArray());
            restored.State.HomeIndoorC.ToArray().ShouldBe(run.State.HomeIndoorC.ToArray());

            CityRun Load(string name, string? restore)
            {
                string snapshots = restore is null ? "" : ""","snapshots":{"restorePath":"cuts.bin"}""";
                string path = Path.Combine(directory.FullName, name + ".json");
                File.WriteAllText(path, $$$"""
                    {"startUtc":"2021-06-29T19:00:00Z","durationSeconds":7200,"engine":"{{{engine}}}","powerCuts":true,
                    "syntheticCity":{"homeCount":12,"circuitCount":1,"transformersPerCircuit":4,"homesPerTransformer":3,"gridKwPerHome":0.3},
                    "weather":{"outdoorC":40}{{{snapshots}}}}
                    """);
                return CityRun.LoadScenario(path, new PublishLag(new FakeTimeProvider()));
            }

            async Task Advance(CityRun city, int seconds)
            {
                for (int second = 0; second < seconds; second++)
                {
                    await city.StepAndPublishAsync((_, _) => Task.CompletedTask, null, null, ct);
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static DailyTemperatureInput Point(float hour, float outdoorC) => new() { Hour = hour, OutdoorC = outdoorC };

    private static string Rejected(string member)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"startUtc\":\"2024-01-01T00:00:00Z\",\"durationSeconds\":60," + member + "}");
            return Should.Throw<InvalidDataException>(() => ScenarioFile.Read(path)).Message;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static ScenarioDefinition WorstCase() =>
        ScenarioFile.Read(Path.Combine(Scenarios(), "worst-case.json")).Build(Scenarios());

    private static string Scenarios()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SpokaneVpp.sln")))
        {
            root = root.Parent;
        }

        return Path.Combine(root!.FullName, "scenarios");
    }
}
