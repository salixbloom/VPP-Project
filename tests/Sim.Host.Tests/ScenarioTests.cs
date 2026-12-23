using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Contracts;
using Contracts.V1;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using MQTTnet;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Grid;
using Tests.Shared;
using Xunit;
using DeviceKind = Sim.Core.Cities.DeviceKind;

namespace Sim.Host.Tests;

public sealed class ScenarioTests
{
    [Theory]
    [InlineData("reference")]
    [InlineData("eventDriven")]
    [Trait("Category", "Determinism")]
    public async Task Interactive_heat_spike_is_sampled_on_the_sim_clock_and_survives_checkpoint(string engine)
    {
        using ScenarioFixture fixture = new();
        string input = $$"""
            {
              "startUtc": "2024-01-01T00:00:00Z",
              "durationSeconds": 5,
              "engine": "{{engine}}",
              "cityPath": "city.bin",
              "weather": { "outdoorC": 22 }
            }
            """;
        CityRun run = CityRun.LoadScenario(fixture.Write("heat.json", input), NewLag());
        CancellationToken ct = TestContext.Current.CancellationToken;
        static Task Send(MqttApplicationMessage _, CancellationToken ct) => Task.CompletedTask;
        await run.StepAndPublishAsync(Send, null, null, ct);
        run.State.OutdoorC.ShouldBe(22f);
        run.InjectHeatSpike();
        await run.StepAndPublishAsync(Send, null, null, ct);
        run.State.OutdoorC.ShouldBe(30f);
        run.HeatSpikeEndSeconds.ShouldBe(3601L);
        string checkpoint = Path.Combine(fixture.Directory, "heat.bin");
        run.SaveCheckpoint(checkpoint);
        // The existing one-hour preset is also the implicit adjustment in a v2
        // checkpoint. Verify restoration of an active event using that older format.
        byte[] current = await File.ReadAllBytesAsync(checkpoint, ct);
        byte[] legacy = current[..^(SHA256.HashSizeInBytes + 2 * sizeof(float) + sizeof(int))];
        BinaryPrimitives.WriteInt32LittleEndian(legacy.AsSpan(8, sizeof(int)), 2);
        await File.WriteAllBytesAsync(checkpoint, [.. legacy, .. SHA256.HashData(legacy)], ct);
        string resumed = input.TrimEnd().TrimEnd('}') + ", \"snapshots\": { \"restorePath\": \"heat.bin\" } }";
        CityRun restored = CityRun.LoadScenario(fixture.Write("heat-resume.json", resumed), NewLag());
        restored.HeatSpikeEndSeconds.ShouldBe(3601L);
        await restored.StepAndPublishAsync(Send, null, null, ct);
        await run.StepAndPublishAsync(Send, null, null, ct);
        restored.State.OutdoorC.ShouldBe(run.State.OutdoorC);
        restored.State.HomeNetKw.ToArray().ShouldBe(run.State.HomeNetKw.ToArray());
    }

    [Fact]
    [Trait("Category", "Analytical")]
    public void Interactive_heat_spike_ends_after_exactly_one_simulated_hour()
    {
        InteractiveWeather weather = new(new ConstantWeather(20, 400));
        weather.Inject(300);
        weather.Sample(299).ShouldBe(new WeatherSample(20, 400));
        weather.Sample(300).ShouldBe(new WeatherSample(28, 400));
        weather.Sample(3899).ShouldBe(new WeatherSample(28, 400));
        weather.Sample(3900).ShouldBe(new WeatherSample(20, 400));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [Trait("Category", "Determinism")]
    public async Task Older_checkpoint_versions_remain_restorable_without_an_interactive_weather_event(int version)
    {
        using ScenarioFixture fixture = new();
        CityRun original = CityRun.LoadScenario(fixture.Scenario("legacy-start.json", 5, []), NewLag());
        CancellationToken ct = TestContext.Current.CancellationToken;
        await original.StepAndPublishAsync((_, _) => Task.CompletedTask, null, null, ct);
        string checkpoint = Path.Combine(fixture.Directory, "legacy.bin");
        original.SaveCheckpoint(checkpoint);
        byte[] current = await File.ReadAllBytesAsync(checkpoint, ct);

        // Version 1 ended at the publication outbox. Version 2 appended two Int64
        // weather-event fields, version 3 two adjustments and version 4 the sky changes. Re-create each version's header and checksum.
        int removed = (version == 1 ? 2 * sizeof(long) : 0) + (version < 3 ? 2 * sizeof(float) : 0) + sizeof(int);
        byte[] legacy = current[..^(SHA256.HashSizeInBytes + removed)];
        BinaryPrimitives.WriteInt32LittleEndian(legacy.AsSpan(8, sizeof(int)), version);
        await File.WriteAllBytesAsync(checkpoint, [.. legacy, .. SHA256.HashData(legacy)], ct);

        CityRun restored = CityRun.LoadScenario(fixture.Scenario("legacy-resume.json", 5, [], restore: "legacy.bin"), NewLag());
        restored.State.SimTimeSeconds.ShouldBe(original.State.SimTimeSeconds);
        restored.HeatSpikeEndSeconds.ShouldBe(-1);
        restored.State.HomeNetKw.ToArray().ShouldBe(original.State.HomeNetKw.ToArray());
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("eventDriven")]
    [Trait("Category", "Determinism")]
    public async Task Custom_temperature_and_sunlight_survive_checkpoint_and_can_be_cleared(string engine)
    {
        using ScenarioFixture fixture = new();
        string input = $$"""
            {"startUtc":"2024-01-01T00:00:00Z","durationSeconds":8,"engine":"{{engine}}",
            "cityPath":"city.bin","weather":{"outdoorC":22,"irradianceWPerM2":400}
            }
            """;
        CityRun run = CityRun.LoadScenario(fixture.Write("weather.json", input), NewLag());
        CancellationToken ct = TestContext.Current.CancellationToken;
        static Task Send(MqttApplicationMessage _, CancellationToken ct) => Task.CompletedTask;
        await run.StepAndPublishAsync(Send, null, null, ct);
        run.ApplyWeather(new WeatherAdjustment(-5, 0.25f, 4));
        await run.StepAndPublishAsync(Send, null, null, ct);
        run.State.OutdoorC.ShouldBe(17);
        run.State.IrradianceWPerM2.ShouldBe(100);
        run.SaveCheckpoint(Path.Combine(fixture.Directory, "weather.bin"));
        string restoredInput = input.TrimEnd().TrimEnd('}') + ", \"snapshots\":{\"restorePath\":\"weather.bin\"}}";
        CityRun restored = CityRun.LoadScenario(fixture.Write("weather-resume.json", restoredInput), NewLag());
        await restored.StepAndPublishAsync(Send, null, null, ct);
        restored.State.OutdoorC.ShouldBe(17);
        restored.State.IrradianceWPerM2.ShouldBe(100);
        restored.WeatherStatus().EndSeconds.ShouldBe(5);
        restored.ApplyWeather(WeatherAdjustment.Clear);
        await restored.StepAndPublishAsync(Send, null, null, ct);
        restored.State.OutdoorC.ShouldBe(22);
        restored.State.IrradianceWPerM2.ShouldBe(400);

        await run.StepAndPublishAsync(Send, null, null, ct);
        await run.StepAndPublishAsync(Send, null, null, ct);
        await run.StepAndPublishAsync(Send, null, null, ct);
        run.WeatherStatus().ShouldBe(new LiveWeatherStatus(5, 22, 400, -1, 0, 1));
        await run.StepAndPublishAsync(Send, null, null, ct);
        run.State.OutdoorC.ShouldBe(22);
        run.State.IrradianceWPerM2.ShouldBe(400);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Initial_battery_charge_is_scenario_configurable_and_defaults_to_empty()
    {
        using ScenarioFixture fixture = new();
        const string Scenario = """
            {"startUtc":"2024-07-15T23:00:00Z","durationSeconds":2,
             "syntheticCity":{"homeCount":20,"adoption":{"battery":1}}}
            """;
        CityRun baseline = CityRun.LoadScenario(fixture.Write("empty-battery.json", Scenario), NewLag());
        baseline.State.Devices.Single(device => device.Kind == DeviceKind.Battery)
            .StateOfChargeFraction.ToArray().ShouldAllBe(soc => soc == 0);
        string charged = Scenario.TrimEnd()[..^1] + ", \"initialBatterySocFraction\":0.8}";
        CityRun run = CityRun.LoadScenario(fixture.Write("charged-battery.json", charged), NewLag());
        run.State.Devices.Single(device => device.Kind == DeviceKind.Battery)
            .StateOfChargeFraction.ToArray().ShouldAllBe(soc => soc == 0.8f);
        run.SaveCheckpoint(Path.Combine(fixture.Directory, "charged.bin"));
        string restored = charged.TrimEnd()[..^1] + ", \"snapshots\":{\"restorePath\":\"charged.bin\"}}";
        CityRun.LoadScenario(fixture.Write("restore-charged.json", restored), NewLag()).State.Devices
            .Single(device => device.Kind == DeviceKind.Battery).StateOfChargeFraction.ToArray().ShouldAllBe(soc => soc == 0.8f);
        string incompatible = Scenario.TrimEnd()[..^1] + ", \"snapshots\":{\"restorePath\":\"charged.bin\"}}";
        Should.Throw<InvalidDataException>(() => CityRun.LoadScenario(fixture.Write("restore-empty.json", incompatible), NewLag()));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Json_adoption_changes_the_generated_city_and_seed_is_repeatable()
    {
        using ScenarioFixture fixture = new();
        string path = fixture.Write("synthetic.json", """
            {
              "startUtc": "2021-06-29T09:30:00Z",
              "durationSeconds": 2,
              "seed": 13,
              "syntheticCity": {
                "homeCount": 20,
                "adoption": { "battery": 1, "enrollment": 1, "solarPv": 0 }
              }
            }
            """);
        ScenarioDefinition scenario = ScenarioFile.Read(path).Build(fixture.Directory);
        scenario.ScheduleOffsetSeconds.ShouldBe(5400);
        scenario.City.Devices.Single(table => table.Kind == DeviceKind.Battery).Count.ShouldBe(20);
        scenario.City.Devices.Single(table => table.Kind == DeviceKind.Battery).Enrolled.ToArray().ShouldAllBe(value => value);
        scenario.City.Devices.Where(table => table.Kind == DeviceKind.SolarPv).Sum(table => table.Count).ShouldBe(0);
        using MemoryStream first = new();
        using MemoryStream second = new();
        CityFile.Write(first, scenario.City);
        CityFile.Write(second, ScenarioFile.Read(path).Build(fixture.Directory).City);
        first.ToArray().ShouldBe(second.ToArray());
    }

    [Theory]
    [InlineData("""{"startUtc":"2021-06-29","durationSeconds":10}""", "startUtc")]
    [InlineData("""{"startUtc":"2021-06-29T00:00:00Z","durationSeconds":0}""", "durationSeconds")]
    [InlineData("""{"startUtc":"2021-06-29T00:00:00Z","durationSeconds":3,"speed":-1}""", "speed")]
    [InlineData("""{"startUtc":"2021-06-29T00:00:00Z","durationSeconds":2,"durationSeconds":3}""", "duplicate")]
    [InlineData("""{"startUtc":"2021-06-29T00:00:00Z","durationSeconds":3,"sead":2}""", "sead")]
    [InlineData("""{"startUtc":"2021-06-29T00:00:00Z","durationSeconds":3,"cityPath":"city.bin","syntheticCity":{}}""", "Choose cityPath, syntheticCity, or spokaneCity")]
    [InlineData("""{"startUtc":"2021-06-29T00:00:00Z","durationSeconds":3,"snapshots":{"path":"city.bin"}}""", "everySeconds")]
    [InlineData("""{"startUtc":"2021-06-29T00:00:00Z","durationSeconds":3,"dispatch":[{"commandId":1,"deviceId":2,"atSeconds":3,"durationSeconds":1,"setpointKw":2}]}""", "Scripted dispatch")]
    [Trait("Category", "Unit")]
    public void Invalid_scenario_names_the_bad_field(string json, string field)
    {
        using ScenarioFixture fixture = new();
        Should.Throw<InvalidDataException>(() => ScenarioFile.Read(fixture.Write("invalid.json", json)))
            .Message.ShouldContain(field, Case.Insensitive);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Historical_weather_uses_the_epoch_and_overrides_on_their_own_boundaries()
    {
        using ScenarioFixture fixture = new();
        fixture.Write("kgeg-temperature.csv", "utc,outdoor_c\n2021-06-29T23:00:00Z,40\n2021-06-30T00:00:00Z,42\n");
        fixture.Write("kgeg-irradiance.csv", "utc,ghi_w_per_m2\n2021-06-29T23:00:00Z,600\n2021-06-30T00:00:00Z,800\n");
        string path = fixture.Write("historical.json", """
            {
              "startUtc": "2021-06-29T23:30:00Z",
              "durationSeconds": 3,
              "cityPath": "city.bin",
              "utcOffsetSeconds": -25200,
              "weather": {
                "historicalDirectory": ".",
                "overrides": [{ "atSeconds": 1, "kind": "heatDome" }]
              }
            }
            """);
        CityRun run = CityRun.LoadScenario(path, NewLag());
        await Tick(run);
        run.State.OutdoorC.ShouldBe(41);
        run.State.IrradianceWPerM2.ShouldBe(700);
        await Tick(run);
        run.State.OutdoorC.ShouldBe(41 + (2f / 3600), 0.00001f);
        await Tick(run);
        run.State.OutdoorC.ShouldBe(41 + (4f / 3600) + (9f / 86_400), 0.00001f);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void City_file_mode_uses_the_event_engine_and_loads_ratings()
    {
        using ScenarioFixture fixture = new();
        fixture.Grid();

        CityRun run = CityRun.Load(Path.Combine(fixture.Directory, "city.bin"), null, NewLag());

        run.Engine.ShouldBe(ScenarioEngine.EventDriven);
        run.HasGrid.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData(", \"engine\":\"eventDriven\"")]
    [Trait("Category", "Equivalence")]
    public async Task Json_event_engine_and_grid_broadcasts_match_reference_through_a_checkpoint(string engineOverride)
    {
        using ScenarioFixture fixture = new();
        string Input(string engineField, string restore) => $$"""
            {
              "startUtc":"2021-06-29T23:00:00Z",
              "durationSeconds":5,
              "cityPath":"city.bin"{{engineField}},
              "frequencyGainKw":100,
              "gridSignals":[
                { "atSeconds":0, "batteryTargetKw":1.25 },
                { "atSeconds":1, "batteryTargetKw":1.25, "frequencyDeviation":0.005 },
                { "atSeconds":2, "batteryTargetKw":1.25, "frequencyDeviation":-0.005 },
                { "atSeconds":3 }
              ]{{restore}}
            }
            """;
        CityRun reference = CityRun.LoadScenario(
            fixture.Write("reference.json", Input(", \"engine\":\"reference\"", "")), NewLag());
        CityRun events = CityRun.LoadScenario(fixture.Write("events.json", Input(engineOverride, "")), NewLag());
        reference.Engine.ShouldBe(ScenarioEngine.Reference);
        events.Engine.ShouldBe(ScenarioEngine.EventDriven);
        float[] powers = [1.25f, 1.75f, 0.75f, 0f, 0f];

        for (int index = 0; index < powers.Length; index++)
        {
            List<(string, string)> expected = [];
            List<(string, string)> actual = [];
            await Tick(reference, Capture(expected));
            await Tick(events, Capture(actual));
            actual.ShouldBe(expected);
            events.State.Devices.Single(device => device.Kind == DeviceKind.Battery).PowerKw[0].ShouldBe(powers[index], 1e-6f);

            if (index == 1)
            {
                reference.SaveCheckpoint(Path.Combine(fixture.Directory, "switch-engine.bin"));
                string resume = Input(engineOverride, ", \"snapshots\": { \"restorePath\": \"switch-engine.bin\" }");
                events = CityRun.LoadScenario(fixture.Write("resume.json", resume), NewLag());
                events.State.SimTimeSeconds.ShouldBe(2);

                string changedPast = resume.Replace("0.005", "0.006", StringComparison.Ordinal);
                Should.Throw<InvalidDataException>(() =>
                    CityRun.LoadScenario(fixture.Write("changed.json", changedPast), NewLag()))
                    .Message.ShouldContain("script events");
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.5)]
    [InlineData(1)]
    [InlineData(4)]
    [Trait("Category", "Unit")]
    public async Task Scripted_dispatch_fires_at_the_same_second_at_every_clock_speed(double speed)
    {
        using ScenarioFixture fixture = new();
        DispatchInput command = fixture.Command(2, 3, 2f);
        CityRun run = CityRun.LoadScenario(fixture.Scenario("paced.json", 5, [command], speed), NewLag());
        FakeTimeProvider wall = new();
        using PeriodicTimer? timer = run.CreateTimer(wall);
        List<DispatchAck> acks = [];
        List<ClockState> clocks = [];

        Task Send(MqttApplicationMessage message, CancellationToken _)
        {
            byte[] payload = message.Payload.ToArray();
            if (message.Topic == Topics.Clock)
            {
                clocks.Add(ClockState.Parser.ParseFrom(payload));
            }
            else if (message.Topic == Topics.Acks(1))
            {
                acks.Add(DispatchAck.Parser.ParseFrom(payload));
            }

            return Task.CompletedTask;
        }

        (timer is null).ShouldBe(speed == 0);
        for (int second = 0; second < 5; second++)
        {
            if (second != 0 && timer is not null)
            {
                TimeSpan interval = TimeSpan.FromSeconds(1 / speed);
                ValueTask<bool> ready = timer.WaitForNextTickAsync(TestContext.Current.CancellationToken);
                wall.Advance(interval - TimeSpan.FromMilliseconds(1));
                ready.IsCompleted.ShouldBeFalse();
                wall.Advance(TimeSpan.FromMilliseconds(1));
                (await ready).ShouldBeTrue();
            }

            await Tick(run, Send);
            acks.Count.ShouldBe(second < 2 ? 0 : 1);
            run.State.SimTimeSeconds.ShouldBe(second + 1);
        }

        acks.Single().SimTimeSeconds.ShouldBe(2);
        acks.Single().Result.ShouldBe(DispatchResult.Accepted);
        clocks.Select(message => message.SimTimeSeconds).ShouldBe([1L, 2L, 3L, 4L, 5L]);
        clocks.ShouldAllBe(clock => clock.RunId == 1 && clock.Mode == (speed == 0 ? ClockMode.AsFastAsPossible
            : speed == 1 ? ClockMode.RealTime : ClockMode.Scaled));
        run.Finished.ShouldBeTrue();
        await Tick(run, Send);
        clocks.Count.ShouldBe(5);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Live_dispatch_cannot_consume_a_scripted_command_id()
    {
        using ScenarioFixture fixture = new();
        DispatchInput scripted = fixture.Command(2, 3, 2f);
        CityRun run = CityRun.LoadScenario(fixture.Scenario("mixed.json", 5, [scripted]), NewLag());
        DispatchCommand live = new()
        {
            CommandId = scripted.CommandId,
            DeviceId = fixture.BatteryId,
            StartTimeSeconds = 0,
            DurationSeconds = 1,
            SetpointKw = 1,
        };
        run.QueueCommand(Topics.Dispatch(1), live).ShouldBeFalse();
        live.CommandId = 42;
        run.QueueCommand(Topics.Dispatch(1), live).ShouldBeTrue();

        List<DispatchAck> acks = [];
        await RunUntil(run, 5, (message, _) =>
        {
            if (message.Topic == Topics.Acks(1))
            {
                acks.Add(DispatchAck.Parser.ParseFrom(message.Payload.ToArray()));
            }

            return Task.CompletedTask;
        });
        acks.Select(ack => (ack.CommandId, ack.SimTimeSeconds, ack.AcceptedKw))
            .ShouldBe([(42UL, 0L, 1f), (scripted.CommandId, 2L, 2f)]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task A_branch_rejects_a_future_script_id_already_queued_or_used_by_live_dispatch()
    {
        using ScenarioFixture fixture = new();
        CityRun original = CityRun.LoadScenario(fixture.Scenario("live.json", 10, []), NewLag());
        original.QueueCommand(Topics.Dispatch(1), new DispatchCommand
        {
            CommandId = 1,
            DeviceId = fixture.BatteryId,
            StartTimeSeconds = 0,
            DurationSeconds = 2,
            SetpointKw = 1,
        }).ShouldBeTrue();

        string file = Path.Combine(fixture.Directory, "live.bin");
        string branch = fixture.Scenario("collision.json", 10, [fixture.Command(5, 2, 2f)], restore: "live.bin");
        original.SaveCheckpoint(file);
        Should.Throw<InvalidDataException>(() => CityRun.LoadScenario(branch, NewLag()))
            .Message.ShouldContain("command ID 1");

        await Tick(original);
        original.SaveCheckpoint(file);
        Should.Throw<InvalidDataException>(() => CityRun.LoadScenario(branch, NewLag()))
            .Message.ShouldContain("command ID 1");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [Trait("Category", "Determinism")]
    public async Task Snapshot_preserves_queues_dispatch_grid_and_partial_meter_totals_through_replay(int workers)
    {
        using ScenarioFixture fixture = new();
        DispatchInput[] commands = [fixture.Command(145, 80, 2f)];
        string input = fixture.Scenario("original.json", 305, commands, gridPath: fixture.Grid());
        ScenarioDefinition scenario = ScenarioFile.Read(input).Build(fixture.Directory);
        SimState state = new(scenario.City);
        DeviceCommunications link = new(state, scenario.File.Seed);
        link.ConfigureDevice(fixture.BatteryId, new DeviceLinkProfile(2, 2, AcknowledgementDelaySeconds: 10,
            RampKwPerSecond: 0.5f), [new DeviceOutage(170, 176)]);
        GridMonitor grid = new(scenario.Ratings!);
        CityRun original = new(new ReferenceEngine(state, maxDegreeOfParallelism: workers, seed: scenario.File.Seed, weather: scenario.BuildWeather(),
            utcOffsetSeconds: scenario.ScheduleOffsetSeconds, communications: link, gridObserver: grid),
            link, NewLag(), grid, scenario);

        await RunUntil(original, 150);
        original.QueueCommand(Topics.Dispatch(1), new DispatchCommand
        {
            CommandId = 42,
            DeviceId = fixture.BatteryId,
            StartTimeSeconds = 253,
            DurationSeconds = 5,
            SetpointKw = 1,
        }).ShouldBeTrue();
        string checkpoint = Path.Combine(fixture.Directory, "saved.bin");
        original.SaveCheckpoint(checkpoint);
        string resuming = fixture.Scenario("restored.json", 305, commands, gridPath: "grid.csv", restore: "saved.bin");
        CityRun restored = CityRun.LoadScenario(resuming, NewLag());
        restored.State.SimTimeSeconds.ShouldBe(150);
        string copy = Path.Combine(fixture.Directory, "copy.bin");
        restored.SaveCheckpoint(copy);
        await AssertSameFile(copy, checkpoint);

        List<(string Topic, string Payload)> expected = [];
        List<(string Topic, string Payload)> actual = [];
        await RunUntil(original, 305, Capture(expected));
        await RunUntil(restored, 305, Capture(actual));
        actual.ShouldBe(expected);
        actual.ShouldContain(message => message.Topic == Topics.Meters(1));
        actual.Count(message => message.Topic == Topics.Acks(1)).ShouldBe(2);
        original.SaveCheckpoint(checkpoint);
        restored.SaveCheckpoint(copy);
        await AssertSameFile(copy, checkpoint);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Branch_can_change_only_future_events_and_a_damaged_snapshot_is_rejected()
    {
        using ScenarioFixture fixture = new();
        DispatchInput command = fixture.Command(12, 4, 1f);
        CityRun original = CityRun.LoadScenario(fixture.Scenario("base.json", 20, [command]), NewLag());
        await RunUntil(original, 8);
        string checkpoint = Path.Combine(fixture.Directory, "branch.bin");
        original.SaveCheckpoint(checkpoint);

        CityRun branch = CityRun.LoadScenario(fixture.Scenario("branch.json", 20,
            [fixture.Command(12, 4, 3f)], restore: "branch.bin"), NewLag());
        await RunUntil(original, 12);
        await RunUntil(branch, 12);
        string originalAtEvent = Path.Combine(fixture.Directory, "original-at-event.bin");
        string branchAtEvent = Path.Combine(fixture.Directory, "branch-at-event.bin");
        original.SaveCheckpoint(originalAtEvent);
        branch.SaveCheckpoint(branchAtEvent);
        await AssertSameFile(originalAtEvent, branchAtEvent);

        await Tick(original);
        await Tick(branch);
        original.State.Devices.Single(device => device.Kind == DeviceKind.Battery).PowerKw[0].ShouldBe(1);
        branch.State.Devices.Single(device => device.Kind == DeviceKind.Battery).PowerKw[0].ShouldBe(3);
        original.SaveCheckpoint(checkpoint);
        Should.Throw<InvalidDataException>(() => CityRun.LoadScenario(
            fixture.Scenario("changed-past.json", 20, [fixture.Command(12, 4, 3f)], restore: "branch.bin"), NewLag()))
            .Message.ShouldContain("only change script events");
        Should.Throw<InvalidDataException>(() => CityRun.LoadScenario(
            fixture.Scenario("changed-seed.json", 20, [command], restore: "branch.bin", seed: 99), NewLag()))
            .Message.ShouldContain("different city, grid, epoch, seed");

        CancellationToken token = TestContext.Current.CancellationToken;
        byte[] bytes = await File.ReadAllBytesAsync(checkpoint, token);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(checkpoint, bytes, token);
        Should.Throw<InvalidDataException>(() => CityRun.LoadScenario(
            fixture.Scenario("damaged.json", 20, [command], restore: "branch.bin"), NewLag()))
            .Message.ShouldContain("checksum");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Periodic_snapshot_replays_the_sealed_step_and_restore_skips_confirmed_messages()
    {
        using ScenarioFixture fixture = new();
        CityRun original = CityRun.LoadScenario(fixture.Scenario("periodic.json", 3, [],
            checkpoint: "periodic.bin", every: 1), NewLag());
        await Should.ThrowAsync<IOException>(() => Tick(original, (message, _) =>
            message.Topic == Topics.Telemetry(1)
                ? Task.FromException(new IOException("connection interrupted"))
                : Task.CompletedTask));
        original.State.SimTimeSeconds.ShouldBe(1);

        CityRun periodic = CityRun.LoadScenario(fixture.Scenario("from-periodic.json", 3, [], restore: "periodic.bin"), NewLag());
        string roundTrip = Path.Combine(fixture.Directory, "round-trip.bin");
        periodic.SaveCheckpoint(roundTrip);
        await AssertSameFile(roundTrip, Path.Combine(fixture.Directory, "periodic.bin"));

        List<(string Topic, string Payload)> pending = [];
        await Tick(periodic, Capture(pending));
        periodic.State.SimTimeSeconds.ShouldBe(1);
        pending.Select(item => item.Topic).ShouldBe([Topics.Telemetry(1), Topics.Telemetry(2), Topics.Clock]);

        original.SaveCheckpoint(Path.Combine(fixture.Directory, "partial.bin"));
        CityRun partial = CityRun.LoadScenario(fixture.Scenario("from-partial.json", 3, [], restore: "partial.bin"), NewLag());
        partial.SaveCheckpoint(roundTrip);
        await AssertSameFile(roundTrip, Path.Combine(fixture.Directory, "partial.bin"));

        pending.Clear();
        await Tick(partial, Capture(pending));
        partial.State.SimTimeSeconds.ShouldBe(1);
        pending.Select(item => item.Topic).ShouldBe([Topics.Telemetry(1), Topics.Clock]);
        await Tick(partial);
        partial.State.SimTimeSeconds.ShouldBe(2);
    }

    private static async Task AssertSameFile(string left, string right)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        byte[] expected = await File.ReadAllBytesAsync(right, token);
        (await File.ReadAllBytesAsync(left, token)).ShouldBe(expected);
    }

    private static PublishLag NewLag() => new(new FakeTimeProvider());

    private static Task Tick(CityRun run, Func<MqttApplicationMessage, CancellationToken, Task>? send = null) =>
        run.StepAndPublishAsync(send ?? Ignore, null, null, TestContext.Current.CancellationToken);

    private static Task Ignore(MqttApplicationMessage message, CancellationToken token) => Task.CompletedTask;

    private static async Task RunUntil(CityRun run, long target, Func<MqttApplicationMessage, CancellationToken, Task>? send = null)
    {
        for (long second = run.State.SimTimeSeconds; second < target; second++)
        {
            await Tick(run, send);
            run.State.SimTimeSeconds.ShouldBe(second + 1);
        }
    }

    private static Func<MqttApplicationMessage, CancellationToken, Task> Capture(List<(string, string)> messages) =>
        (message, _) =>
        {
            messages.Add((message.Topic, Convert.ToHexString(message.Payload.ToArray())));
            return Task.CompletedTask;
        };

    private sealed class ScenarioFixture : IDisposable
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        private readonly DirectoryInfo _directory = System.IO.Directory.CreateTempSubdirectory("vpp-scenario-");

        internal ScenarioFixture()
        {
            City city = new TestCityBuilder().WithTransformer(0, 1).WithTransformer(1, 1)
                .WithDevice(DeviceKind.BaseLoad, [0, 1])
                .WithDevice(DeviceKind.Battery, [0])
                .WithDevice(DeviceKind.SolarPv, [1])
                .WithDevice(DeviceKind.WaterHeater, [0])
                .WithDevice(DeviceKind.EvCharger, [1]).Build();
            BatteryId = city.Devices.Single(table => table.Kind == DeviceKind.Battery).DeviceIds[0];
            CityFile.WriteFile(Path.Combine(Directory, "city.bin"), city);
        }

        internal string Directory => _directory.FullName;
        internal uint BatteryId { get; }

        internal DispatchInput Command(long time, uint length, float power) => new()
        {
            AtSeconds = time,
            CommandId = 1,
            DeviceId = BatteryId,
            DurationSeconds = length,
            SetpointKw = power,
        };

        internal string Scenario(string name, int duration, DispatchInput[] commands, double speed = 0,
            string? gridPath = null, string? restore = null, string? checkpoint = null, int? every = null, ulong seed = 21)
        {
            return Write(name, JsonSerializer.Serialize(new
            {
                startUtc = "2021-06-29T23:00:00Z",
                cityPath = "city.bin",
                gridPath,
                durationSeconds = duration,
                seed,
                speed,
                weather = new { outdoorC = 22, irradianceWPerM2 = 800 },
                dispatch = commands,
                snapshots = restore is null && checkpoint is null ? null : new SnapshotInput(checkpoint, every, restore),
            }, Web));
        }

        internal string Grid()
        {
            Write("grid.csv", """
                level,id,parent_id,first_child_id,child_count,design_kw,rating_kw
                transformer,1,1,1,1,1,2
                transformer,2,2,2,1,1,2
                circuit,1,1,1,1,1,2
                circuit,2,1,2,1,1,2
                substation,1,0,1,2,2,10
                """);
            return "grid.csv";
        }

        internal string Write(string name, string contents)
        {
            string path = Path.Combine(Directory, name);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            foreach (FileInfo file in _directory.EnumerateFiles())
            {
                file.Delete();
            }

            _directory.Delete();
        }
    }
}
