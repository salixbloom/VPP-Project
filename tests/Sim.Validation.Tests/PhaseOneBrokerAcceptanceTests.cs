using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Contracts;
using Contracts.V1;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Sim.Core.Cities;
using Sim.Host;
using Tests.Shared;
using Xunit;

namespace Sim.Validation.Tests;

/// <summary>Runs the long Phase 1 acceptance scenarios through the real host publisher and broker.</summary>
[Trait("Category", "EndToEnd")]
public sealed class PhaseOneBrokerAcceptanceTests
{
    private const int WeekSeconds = 7 * 86_400;
    private const int SpokaneHomes = 97_446;
    private const int WeekCheckpointSeconds = 3600;
    private const int MillionHomes = 1_000_000;
    private const double MillionCityLagLimitSeconds = 15;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [Fact]
    public Task Reference_Spokane_heat_dome_week() => RunSpokaneAsync("spokane-week", WeekSeconds);

    [Fact]
    public Task Reference_Spokane_broker_smoke() => RunSpokaneAsync("spokane-smoke", 300);

    [Fact]
    public Task Event_engine_million_homes_through_a_meter_interval()
    {
        const int Duration = 300;
        return RunAsync("million-homes", Duration, MillionHomes, ScenarioEngine.EventDriven, new
        {
            startUtc = "2024-01-14T00:50:00Z",
            durationSeconds = Duration,
            speed = 0,
            engine = "eventDriven",
            syntheticCity = new
            {
                homeCount = MillionHomes,
                substationCount = 100,
                circuitCount = 2000,
                transformersPerCircuit = 25,
                homesPerTransformer = 20,
            },
            weather = new { outdoorC = -12, irradianceWPerM2 = 300 },
        }, MillionCityLagLimitSeconds);
    }

    private static Task RunSpokaneAsync(string name, int seconds)
    {
        string cache = Environment.GetEnvironmentVariable("VPP_VALIDATION_CACHE")
            ?? throw new InvalidOperationException("Set VPP_VALIDATION_CACHE to the calibrated Spokane data cache.");
        return RunAsync(name, seconds, SpokaneHomes, ScenarioEngine.Reference, new
        {
            startUtc = "2021-06-24T07:00:00Z",
            durationSeconds = seconds,
            speed = 0,
            engine = "reference",
            utcOffsetSeconds = -7 * 3600,
            cityPath = Path.Combine(cache, "spokane-city", "spokane.city"),
            weather = new { historicalDirectory = Path.Combine(cache, "validation", "weather-2021") },
        }, maximumLagSeconds: null, checkpointEvery: seconds == WeekSeconds ? WeekCheckpointSeconds : 0);
    }

    [Fact]
    public async Task Broker_acceptance_resumes_at_a_verified_meter_boundary()
    {
        const int Duration = 600;
        var scenario = new
        {
            startUtc = "2024-01-14T00:50:00Z",
            durationSeconds = Duration,
            speed = 0,
            syntheticCity = new { homeCount = 40, circuitCount = 2, transformersPerCircuit = 1, homesPerTransformer = 20 },
        };
        string name = $"resume-smoke-{Guid.NewGuid():N}";
        await RunAsync(name, Duration, 40, ScenarioEngine.EventDriven, scenario, 15, checkpointEvery: 300, pauseAt: 300);
        await RunAsync(name, Duration, 40, ScenarioEngine.EventDriven, scenario, 15, checkpointEvery: 300);
    }

    private static async Task RunAsync<T>(string name, int duration, int homes, ScenarioEngine engine, T scenario,
        double? maximumLagSeconds, int checkpointEvery = 0, int pauseAt = 0)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string parent = Environment.GetEnvironmentVariable("VPP_ACCEPTANCE_OUTPUT")
            ?? throw new InvalidOperationException("Set VPP_ACCEPTANCE_OUTPUT to the acceptance report directory.");
        string output = Path.Combine(parent, name);
        Directory.CreateDirectory(output);
        string scenarioPath = Path.Combine(output, "scenario.json");
        string resumePath = Path.Combine(output, "resume.json");
        ResumeState? prior = null;
        JsonObject input = JsonSerializer.SerializeToNode(scenario, Json)!.AsObject();
        if (checkpointEvery > 0 && File.Exists(resumePath) && !File.Exists(Path.Combine(output, "result.json")))
        {
            prior = JsonSerializer.Deserialize<ResumeState>(await File.ReadAllTextAsync(resumePath, ct), Json)
                ?? throw new InvalidDataException("The acceptance checkpoint has no validation state.");
            input["snapshots"] = new JsonObject { ["restorePath"] = SnapshotName(prior.SimulatedSeconds) };
        }

        await File.WriteAllTextAsync(scenarioPath, input.ToJsonString(Json), ct);
        PublishLag lag = new(TimeProvider.System);
        CityRun run = CityRun.LoadScenario(scenarioPath, lag);
        City city = run.State.City;
        Assert.Equal(prior?.SimulatedSeconds ?? 0, run.State.SimTimeSeconds);
        Assert.Equal(homes, city.HomeCount);
        Assert.Equal(engine, run.Engine);
        Assert.Equal(engine == ScenarioEngine.Reference, run.HasGrid);

        await using MosquittoFixture broker = new();
        await broker.StartAsync(ct);
        MqttClientFactory factory = new();
        using IMqttClient sink = factory.CreateMqttClient();
        using IMqttClient publisher = factory.CreateMqttClient();
        await sink.ConnectAsync(Options(broker, "phase-one-sink"), ct);
        await publisher.ConnectAsync(Options(broker, "phase-one-publisher"), ct);

        Receiver receiver = new(city, duration, checkpointEvery, prior);
        sink.ApplicationMessageReceivedAsync += receiver.Receive;
        MqttClientSubscribeOptions subscription = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(Topics.Clock, MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTopicFilter("sim/+/meters", MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTopicFilter(Topics.Telemetry(1), MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTopicFilter(Topics.Telemetry((uint)city.CircuitCount), MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        MqttClientSubscribeResult subscribed = await sink.SubscribeAsync(subscription, ct);
        Assert.Equal(4, subscribed.Items.Count);
        Assert.All(subscribed.Items, item => Assert.Equal(MqttClientSubscribeResultCode.GrantedQoS1, item.ResultCode));

        long publications = prior?.Acknowledged ?? 0;
        async Task Send(MqttApplicationMessage message, CancellationToken token)
        {
            await BrokerConnection.PublishAsync(publisher, message, token);
            Interlocked.Increment(ref publications);
        }

        Stopwatch elapsed = Stopwatch.StartNew();
        float maxOutdoorC = prior?.MaxOutdoorC ?? float.NegativeInfinity;
        double priorWallSeconds = prior?.WallSeconds ?? 0;
        double priorMaximumLag = prior?.MaximumAcknowledgementSeconds ?? 0;
        int firstSecond = checked((int)run.State.SimTimeSeconds + 1);
        int previousCheckpoint = firstSecond - 1;
        string progress = Path.Combine(output, "progress.jsonl");
        await using StreamWriter samples = new(progress, append: prior is not null) { AutoFlush = true };
        for (int second = firstSecond; second <= duration; second++)
        {
            await run.StepAndPublishAsync(Send, null, null, ct);
            maxOutdoorC = Math.Max(maxOutdoorC, run.State.OutdoorC);
            if (receiver.Completion.Task.IsFaulted)
            {
                await receiver.Completion.Task;
            }

            if (second % 300 == 0 || second == 1)
            {
                PublishLagSnapshot current = lag.Snapshot();
                Assert.Equal(0, current.PendingMessages);
                await samples.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    simulatedSeconds = second,
                    wallSeconds = priorWallSeconds + elapsed.Elapsed.TotalSeconds,
                    maxOutdoorC,
                    acknowledged = publications,
                    maximumAcknowledgementSeconds = Math.Max(priorMaximumLag, current.MaximumAcknowledgementSeconds),
                }));
            }

            if (checkpointEvery > 0 && second < duration && second % checkpointEvery == 0)
            {
                await receiver.WaitForCheckpointAsync(second, ct);
                var saved = new ResumeState(second, publications, receiver.TelemetryReadings, receiver.EnergyKwh, maxOutdoorC,
                    priorWallSeconds + elapsed.Elapsed.TotalSeconds,
                    Math.Max(priorMaximumLag, lag.Snapshot().MaximumAcknowledgementSeconds));
                run.SaveCheckpoint(Path.Combine(output, SnapshotName(second)));
                string pendingResume = resumePath + ".tmp";
                await File.WriteAllTextAsync(pendingResume, JsonSerializer.Serialize(saved, Json), ct);
                File.Move(pendingResume, resumePath, overwrite: true);
                if (previousCheckpoint > 0)
                {
                    File.Delete(Path.Combine(output, SnapshotName(previousCheckpoint)));
                }

                previousCheckpoint = second;
                if (pauseAt == second)
                {
                    return;
                }
            }
        }

        await receiver.Completion.Task.WaitAsync(TimeSpan.FromSeconds(90), ct);
        Assert.True(run.Finished);
        Assert.Equal(duration, run.State.SimTimeSeconds);
        long expectedTelemetry = (long)duration * city.CircuitCount;
        long expectedMeters = (duration / 300L) * city.CircuitCount;
        Assert.True(publications >= expectedTelemetry + expectedMeters + duration);
        Assert.Equal(expectedMeters, receiver.MeterBatches);
        Assert.Equal((duration / 300L) * homes, receiver.MeterIntervals);
        Assert.Equal(duration * 2L, receiver.TelemetryBatches);
        Assert.True(receiver.TelemetryReadings > 0);
        Assert.True(receiver.EnergyKwh > 0);
        PublishLagSnapshot final = lag.Snapshot();
        final = final with { MaximumAcknowledgementSeconds = Math.Max(priorMaximumLag, final.MaximumAcknowledgementSeconds) };
        Assert.Equal(0, final.PendingMessages);
        Assert.Equal(0, final.OldestPendingSeconds);
        if (maximumLagSeconds is double limit)
        {
            Assert.InRange(final.MaximumAcknowledgementSeconds, 0, limit);
        }
        else if (duration == WeekSeconds)
        {
            Assert.True(maxOutdoorC >= 40f, "The historical Spokane heat-dome run must actually reach extreme heat.");
        }

        await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
        {
            homes,
            circuits = city.CircuitCount,
            engine = engine.ToString(),
            simulatedSeconds = duration,
            wallSeconds = priorWallSeconds + elapsed.Elapsed.TotalSeconds,
            maxOutdoorC,
            acknowledged = publications,
            receiver.MeterBatches,
            receiver.MeterIntervals,
            receiver.TelemetryBatches,
            receiver.TelemetryReadings,
            receiver.EnergyKwh,
            lag = final,
        }, Json), ct);
    }

    private static string SnapshotName(int second) => FormattableString.Invariant($"verified-{second}.snapshot");

    private sealed record ResumeState(int SimulatedSeconds, long Acknowledged, long TelemetryReadings, double EnergyKwh,
        float MaxOutdoorC, double WallSeconds, double MaximumAcknowledgementSeconds);

    private static MqttClientOptions Options(MosquittoFixture broker, string id) =>
        new MqttClientOptionsBuilder().WithClientId(id).WithTcpServer(broker.Host, broker.Port)
            .WithProtocolVersion(MqttProtocolVersion.V500).Build();

    // One subscriber processes messages in broker order. The final clock is published after all
    // telemetry and meter acknowledgements at the final tick, so it also fences the receive checks.
    private sealed class Receiver
    {
        private readonly City _city;
        private readonly long _duration;
        private readonly int _checkpointEvery;
        private readonly long[] _meterSequences;
        private readonly long[] _telemetrySequences;
        private readonly Channel<long> _checkpoints = Channel.CreateUnbounded<long>();
        private long _clock;

        internal Receiver(City city, long duration, int checkpointEvery, ResumeState? prior)
        {
            _city = city;
            _duration = duration;
            _checkpointEvery = checkpointEvery;
            _clock = prior?.SimulatedSeconds ?? 0;
            _meterSequences = new long[city.CircuitCount];
            _telemetrySequences = new long[city.CircuitCount];
            Array.Fill(_meterSequences, _clock / 300);
            Array.Fill(_telemetrySequences, _clock);
            MeterBatches = (_clock / 300) * city.CircuitCount;
            MeterIntervals = (_clock / 300) * city.HomeCount;
            TelemetryBatches = _clock * 2;
            TelemetryReadings = prior?.TelemetryReadings ?? 0;
            EnergyKwh = prior?.EnergyKwh ?? 0;
        }

        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long MeterBatches { get; private set; }
        internal long MeterIntervals { get; private set; }
        internal long TelemetryBatches { get; private set; }
        internal long TelemetryReadings { get; private set; }
        internal double EnergyKwh { get; private set; }

        internal async Task WaitForCheckpointAsync(int second, CancellationToken ct)
        {
            long observed = await _checkpoints.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(90), ct);
            Assert.Equal(second, observed);
        }

        internal Task Receive(MqttApplicationMessageReceivedEventArgs args)
        {
            try
            {
                MqttApplicationMessage message = args.ApplicationMessage;
                Assert.True(Topics.TryParse(message.Topic, out TopicKind kind, out uint circuit));
                if (kind == TopicKind.Clock)
                {
                    ClockState clock = ClockState.Parser.ParseFrom(message.Payload.ToArray());
                    Assert.Equal(++_clock, clock.SimTimeSeconds);
                    if (_clock == _duration)
                    {
                        Completion.TrySetResult();
                    }
                    else if (_checkpointEvery > 0 && _clock % _checkpointEvery == 0)
                    {
                        _checkpoints.Writer.TryWrite(_clock);
                    }
                }
                else if (kind == TopicKind.Meters)
                {
                    CountMeter(circuit, MeterBatch.Parser.ParseFrom(message.Payload.ToArray()));
                }
                else
                {
                    Assert.Equal(TopicKind.Telemetry, kind);
                    CountTelemetry(circuit, TelemetryBatch.Parser.ParseFrom(message.Payload.ToArray()));
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or OverflowException or Xunit.Sdk.XunitException)
            {
                Completion.TrySetException(error);
                _checkpoints.Writer.TryComplete(error);
            }

            return Task.CompletedTask;
        }

        private void CountMeter(uint circuit, MeterBatch batch)
        {
            int index = checked((int)circuit - 1);
            long sequence = ++_meterSequences[index];
            RegionRange homes = _city.CircuitRanges[index];
            if (batch.CircuitId != circuit || batch.Sequence != (ulong)sequence
                || batch.SimTimeSeconds != sequence * 300 || batch.Intervals.Count != homes.Count)
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                    $"Invalid meter batch for circuit {circuit}, interval {sequence}."));
            }

            for (int row = 0; row < homes.Count; row++)
            {
                MeterInterval interval = batch.Intervals[row];
                if (interval.HomeId != _city.HomeIds[homes.Start + row]
                    || interval.IntervalStartSeconds != batch.SimTimeSeconds - 300 || interval.IntervalDurationSeconds != 300
                    || !double.IsFinite(interval.ImportKwh) || interval.ImportKwh < 0
                    || !double.IsFinite(interval.ExportKwh) || interval.ExportKwh < 0)
                {
                    throw new InvalidDataException("Invalid household meter interval.");
                }

                EnergyKwh += interval.ImportKwh + interval.ExportKwh;
            }

            MeterBatches++;
            MeterIntervals += homes.Count;
        }

        private void CountTelemetry(uint circuit, TelemetryBatch batch)
        {
            long sequence = ++_telemetrySequences[circuit - 1];
            Assert.Equal(circuit, batch.CircuitId);
            Assert.Equal((ulong)sequence, batch.Sequence);
            Assert.Equal(sequence, batch.SimTimeSeconds);
            foreach (DeviceReading reading in batch.Readings)
            {
                if (reading.DeviceId == 0 || reading.SimTimeSeconds > sequence || !float.IsFinite(reading.PowerKw))
                {
                    throw new InvalidDataException("Invalid device telemetry.");
                }
            }

            TelemetryBatches++;
            TelemetryReadings += batch.Readings.Count;
        }
    }
}
