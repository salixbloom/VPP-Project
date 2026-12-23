using Contracts;
using MQTTnet;
using Shouldly;
using Sim.Weather;
using Xunit;

namespace Sim.Host.Tests;

/// <summary>Skies in scenarios, in checkpoints and for the operator (decision 0082).</summary>
public sealed class CitySkyTests : IDisposable
{
    private const string Base = """
        "startUtc":"2024-07-15T18:00:00Z","durationSeconds":1200,"seed":5,
        "syntheticCity":{"homeCount":40,"circuitCount":2,"transformersPerCircuit":1,"homesPerTransformer":20,"adoption":{"solarPv":1}}
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("sky-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    [Trait("Category", "Unit")]
    public void Scenario_sky_starts_and_changes_on_time()
    {
        CityRun run = Load("""{"irradianceWPerM2":800,"sky":[{"atSeconds":0,"kind":"overcastHigh"},{"atSeconds":600,"kind":"clear"}]}""");

        SkyStatus overcast = CitySky.Describe(run.Sky!, 0);
        overcast.Kind.ShouldBe("OvercastHigh");
        overcast.AveragePercent.ShouldBeInRange(5, 10);
        overcast.Field.ShouldAllBe(value => value >= 12 && value <= 26);
        overcast.Field.Length.ShouldBe(overcast.Columns * overcast.Columns);
        CitySky.Describe(run.Sky!, 900).AveragePercent.ShouldBe(100);
        CitySky.Describe(Load("""{"irradianceWPerM2":800}""").Sky!, 0).Kind.ShouldBe("Clear");
    }

    [Fact]
    [Trait("Category", "Analytical")]
    public void Heavy_overcast_on_a_winter_day_leaves_solar_panels_under_one_percent()
    {
        // The checked-in winter day, with high overcast from start to end. Panels are rated at 1,000 W/m².
        DirectoryInfo root = new(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "SpokaneVpp.sln")))
        {
            root = root.Parent!;
        }

        string scenarios = Path.Combine(root.FullName, "scenarios");
        ScenarioDefinition winter = ScenarioFile.Read(Path.Combine(scenarios, "dashboard-winter-day-1k.json")).Build(scenarios);
        Sky heavy = CitySky.Over(winter.City, winter.File.Seed, [new SkyChange(0, SkyKind.OvercastHigh)]);
        double[] share = [.. Enumerable.Range(0, 1440).Select(minute => minute * 60L)
            .Select(time => winter.BaselineWeather.Sample(time).IrradianceWPerM2 * heavy.SunFraction(0, time) / 1000.0)];

        share.Average().ShouldBeInRange(0.002, 0.01);
        TestContext.Current.TestOutputHelper!.WriteLine($"day average {share.Average():P2}, peak {share.Max():P2}");
        share.Max().ShouldBeLessThan(0.035);
    }

    [Theory]
    [InlineData("""{"sky":[{"atSeconds":1200,"kind":"clear"}]}""")]
    [InlineData("""{"sky":[{"atSeconds":5,"kind":"clear"},{"atSeconds":5,"kind":"overcastHigh"}]}""")]
    [InlineData("""{"historicalDirectory":"measured","sky":[{"atSeconds":5,"kind":"clear"}]}""")]
    [Trait("Category", "Unit")]
    public void Invalid_skies_are_rejected(string weather) =>
        Should.Throw<InvalidDataException>(() => Load(weather)).Message.ShouldContain("weather.sky");

    [Fact]
    [Trait("Category", "Unit")]
    public void Each_home_gets_the_sunlight_at_its_place_on_the_map()
    {
        CityRun run = Load("""{"sky":[{"atSeconds":0,"kind":"brokenCloud"}]}""");
        for (int home = 0; home < 40; home++)
        {
            (float x, float y) = CityLayout.PositionOf(home / 20, 2, home % 20, 20);
            run.Sky!.SunFraction(home, 300).ShouldBe(run.Sky.SunFractionAt(x, y, 300));
        }
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("eventDriven")]
    [Trait("Category", "Determinism")]
    public async Task An_operators_sky_survives_a_checkpoint(string engine)
    {
        const string Weather = """{"irradianceWPerM2":800}""";
        CityRun run = Load(Weather, $"\"engine\":\"{engine}\"");
        await StepAsync(run, 5);
        run.ChangeSky(SkyKind.BrokenCloud);
        await StepAsync(run, 200);
        run.SaveCheckpoint(Path.Combine(_directory, "sky.bin"));
        CityRun restored = Load(Weather, $"\"engine\":\"{engine}\",\"snapshots\":{{\"restorePath\":\"sky.bin\"}}");

        CitySky.Describe(restored.Sky!, 205).Kind.ShouldBe("BrokenCloud");
        await StepAsync(run, 200);
        await StepAsync(restored, 200);
        restored.State.HomeNetKw.ToArray().ShouldBe(run.State.HomeNetKw.ToArray());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task A_branch_may_change_only_the_sky_still_to_come()
    {
        const string Overcast = """{"atSeconds":3,"kind":"overcastHigh"}""";
        CityRun run = Load($$"""{"sky":[{{Overcast}}]}""");
        await StepAsync(run, 10);
        run.SaveCheckpoint(Path.Combine(_directory, "sky.bin"));

        const string Restore = "\"snapshots\":{\"restorePath\":\"sky.bin\"}";
        Load($$"""{"sky":[{{Overcast}},{"atSeconds":50,"kind":"clear"}]}""", Restore).State.SimTimeSeconds.ShouldBe(10);
        Should.Throw<InvalidDataException>(() => Load("""{"sky":[{"atSeconds":3,"kind":"clear"}]}""", Restore));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Operator_requests_need_a_sky_to_change()
    {
        SimControlState control = new();
        control.RequestSky(SkyKind.OvercastLow).ShouldBeFalse();
        control.DescribeSky().ShouldBeNull();

        control.InitializeSky(Load("{}").Sky);
        control.RequestSky((SkyKind)9).ShouldBeFalse();
        control.TakeSkyRequest().ShouldBeNull();
        control.RequestSky(SkyKind.OvercastLow).ShouldBeTrue();
        control.TakeSkyRequest().ShouldBe(SkyKind.OvercastLow);
        control.TakeSkyRequest().ShouldBeNull();
    }

    private static async Task StepAsync(CityRun run, int steps)
    {
        for (int step = 0; step < steps; step++)
        {
            await run.StepAndPublishAsync((_, _) => Task.CompletedTask, null, null, TestContext.Current.CancellationToken);
        }
    }

    private CityRun Load(string weather, string extra = "\"speed\":0")
    {
        string path = Path.Combine(_directory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $"{{{Base},{extra},\"weather\":{weather}}}");
        return CityRun.LoadScenario(path, new PublishLag(TimeProvider.System));
    }
}
