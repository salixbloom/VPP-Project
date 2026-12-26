using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Contracts;
using Contracts.V1;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using ServiceDefaults;

namespace Sim.Host;

/// <summary>
/// Runs a rated city when configured and otherwise publishes the Phase 0.6 telemetry stub.
/// <para>
/// The point of the stub is to prove the pipeline end to end: a batch serialized through
/// <see cref="MessageSerializer"/>, published on the topic layout from decision 0005, received by
/// <c>Vpp.Ingest</c>, with one trace spanning publish and receive.
/// </para>
/// </summary>
internal sealed partial class TelemetryPublisher : BackgroundService
{
    private static readonly ActivitySource Activity = new(TelemetryNames.SimActivitySource);
    private static readonly Stage WaitForVppStage = StageTimings.Stage("step/4 wait for the VPP");
    private static readonly Stage PaceStage = StageTimings.Stage("step/5 hold the chosen speed");
    private static readonly Meter Meter = new(TelemetryNames.SimMeter);
    private static readonly Counter<long> BatchesPublished =
        Meter.CreateCounter<long>("sim.batches_published", "batches", "Telemetry batches published");

    /// <summary>The one circuit the stub pretends to simulate.</summary>
    private const uint CircuitId = 1;

    private const int MaxConnectAttempts = 30;
    private const string DispatchWildcard = "vpp/dispatch/+";
    private static readonly TimeSpan BacklogPoll = TimeSpan.FromMilliseconds(5);

    private readonly ILogger<TelemetryPublisher> _logger;
    private readonly IConfiguration _config;
    private readonly PublishLog _log;
    private readonly PublishLag _lag;
    private readonly SimulationMetrics _metrics;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly SimControlState _control;

    private ulong _sequence;
    private long _simTimeSeconds;

    public TelemetryPublisher(
        ILogger<TelemetryPublisher> logger, IConfiguration config, PublishLog log, PublishLag lag,
        SimulationMetrics metrics, IHostApplicationLifetime lifetime, SimControlState control)
    {
        _logger = logger;
        _config = config;
        _log = log;
        _lag = lag;
        _metrics = metrics;
        _lifetime = lifetime;
        _control = control;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? scenarioPath = _config["SIM_SCENARIO_PATH"];
        string? cityPath = _config["SIM_CITY_PATH"];
        CityRun? city = !string.IsNullOrWhiteSpace(scenarioPath) ? CityRun.LoadScenario(scenarioPath, _lag)
            : string.IsNullOrWhiteSpace(cityPath) ? null : CityRun.Load(cityPath, _config["SIM_GRID_PATH"], _lag);
        string host = _config["MQTT_BROKER_HOST"] ?? "localhost";
        int port = int.TryParse(_config["MQTT_BROKER_PORT"], out int p) ? p : 1883;

        // Decision 0004 fixes market and meter intervals at 5 min, but a stub emitting one
        // message every five minutes would make the end-to-end test glacial. Deliberately short
        // and configurable; the city uses its own telemetry and meter cadence.
        int intervalSeconds =
            int.TryParse(_config["PUBLISH_INTERVAL_SECONDS"], out int i) ? i : 2;

        var factory = new MqttClientFactory();
        using IMqttClient client = factory.CreateMqttClient();

        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"sim-host-{Environment.ProcessId}")
            .WithCleanSession()
            // MQTT 5 is required, not merely preferred: user properties carry the W3C trace
            // context, and 3.1.1 has no equivalent. Falling back would silently break the
            // publish-to-receive trace that PLAN.md 0.6 asserts.
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        await ConnectWithRetryAsync(client, options, host, port, stoppingToken)
            .ConfigureAwait(false);

        if (city is null)
        {
            await PublishStubAsync(client, intervalSeconds, stoppingToken).ConfigureAwait(false);
        }
        else
        {
            city.Metrics = _metrics;
            _control.InitializeSpeed(city.DefaultSpeed);
            _control.InitializeCalendar(city.LocalStart);
            _control.InitializeSky(city.Sky);
            if (city.SupportsHeatSpike)
            {
                _control.EnableHeatSpike();
            }

            LogCityMode(city.Engine, city.HasGrid);
            await PublishCityAsync(city, client, options, host, port, stoppingToken).ConfigureAwait(false);
        }

        if (client.IsConnected)
        {
            await client.DisconnectAsync(cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (city?.Finished == true)
        {
            long completedAt = city.State.SimTimeSeconds;
            _control.ReportCompleted(completedAt);

            // Decision 0078: a scripted run exits when it is done. Behind the dashboard, exiting
            // would take the control and health endpoints away from an operator still using them.
            if (_config.GetValue<bool>("SIM_HOLD_WHEN_COMPLETE"))
            {
                LogHoldingCompletedRun(completedAt);
            }
            else
            {
                _lifetime.StopApplication();
            }
        }
    }

    private async Task PublishCityAsync(CityRun city, IMqttClient client, MqttClientOptions options,
        string host, int port, CancellationToken stoppingToken)
    {
        VppBacklog backlog = new(city.State.City.CircuitCount, TimeProvider.System);
        client.ApplicationMessageReceivedAsync += args => HandleMessageAsync(city, backlog, args.ApplicationMessage);
        bool subscribed = false;
        StepPacer pacer = new(TimeProvider.System);
        MqttApplicationMessage registryMessage = BuildRegistryMessage(CityRegistry.Build(city.State.City, city.RunId, city.Placement));

        async Task Send(MqttApplicationMessage message, CancellationToken token)
        {
            await RatedGridRun.PublishAsync(client, message, token).ConfigureAwait(false);
            backlog.Published(message.Topic, city.State.SimTimeSeconds);
        }

        try
        {
            while (!city.Finished && !stoppingToken.IsCancellationRequested)
            {
                if (_control.Paused)
                {
                    pacer.Reset();
                    _control.ReportWaitingForVpp(false);
                    await Task.Delay(TimeSpan.FromMilliseconds(200), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    if (!client.IsConnected)
                    {
                        subscribed = false;
                        await ConnectWithRetryAsync(client, options, host, port, stoppingToken).ConfigureAwait(false);
                    }

                    if (!subscribed)
                    {
                        await RatedGridRun.PublishAsync(client, registryMessage, stoppingToken).ConfigureAwait(false);
                        MqttClientSubscribeResult result = await client.SubscribeAsync(CreateDispatchSubscription(), stoppingToken)
                            .ConfigureAwait(false);
                        if (result.Items.Count != 1 || result.Items.Single().ResultCode != MqttClientSubscribeResultCode.GrantedQoS1)
                        {
                            throw new InvalidOperationException("The broker did not grant the city dispatch subscription at QoS 1.");
                        }

                        await client.SubscribeAsync(Topics.Progress, MqttQualityOfServiceLevel.AtLeastOnce, stoppingToken)
                            .ConfigureAwait(false);
                        subscribed = true;
                    }

                    bool wait = backlog.ShouldWait();
                    _control.ReportWaitingForVpp(backlog.HoldingBack);
                    if (wait)
                    {
                        using (WaitForVppStage.Measure())
                        {
                            await Task.Delay(BacklogPoll, stoppingToken).ConfigureAwait(false);
                        }

                        continue;
                    }

                    if (_control.TakeWeatherRequest() is { } adjustment)
                    {
                        city.ApplyWeather(adjustment);
                    }

                    if (_control.TakeSkyRequest() is { } sky)
                    {
                        city.ChangeSky(sky);
                    }

                    await city.StepAndPublishAsync(Send, RecordPublished, Activity, stoppingToken,
                        _control.CommsOutage, _control.SpeedMultiplier).ConfigureAwait(false);
                    _control.ReportWeather(city.WeatherStatus());
                    _control.ReportHomesWithoutPower(city.HomesOut);
                }
                catch (Exception exception) when (exception is IOException or MqttCommunicationException)
                {
                    LogRetryPending(_lag.Snapshot().PendingMessages, exception);
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                }

                TimeSpan untilNext = pacer.AfterStep(_control.SpeedMultiplier);
                if (untilNext > TimeSpan.Zero && !city.Finished)
                {
                    using (PaceStage.Measure())
                    {
                        await Task.Delay(untilNext, stoppingToken).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            int pending = _lag.Snapshot().PendingMessages;
            if (pending > 0)
            {
                LogStoppedWithPending(pending);
            }
        }
    }

    internal static MqttClientSubscribeOptions CreateDispatchSubscription() => new MqttClientSubscribeOptionsBuilder()
        .WithTopicFilter(DispatchWildcard, MqttQualityOfServiceLevel.AtLeastOnce,
            retainAsPublished: true, retainHandling: MqttRetainHandling.DoNotSendOnSubscribe)
        .Build();

    private Task HandleMessageAsync(CityRun city, VppBacklog backlog, MqttApplicationMessage message)
    {
        if (message.Topic != Topics.Progress)
        {
            return HandleDispatchAsync(city, message);
        }

        // Flow control rather than a modelled link, so a simulated outage does not cut it.
        if (MessageSerializer.TryParse(IngestProgress.Parser, message.Payload.ToArray(), out IngestProgress? progress)
            && progress is not null)
        {
            backlog.Report(progress);
        }

        return Task.CompletedTask;
    }

    private Task HandleDispatchAsync(CityRun city, MqttApplicationMessage message)
    {
        if (_control.CommsOutage)
        {
            return Task.CompletedTask;
        }

        if (message.Retain || !MessageSerializer.TryParse(DispatchCommand.Parser, message.Payload.ToArray(), out DispatchCommand? command)
            || command is null || !city.QueueCommand(message.Topic, command))
        {
            LogInvalidDispatch();
        }

        return Task.CompletedTask;
    }

    private void RecordPublished(TelemetryBatch batch, Activity? activity)
    {
        BatchesPublished.Add(1);
        _log.Record(batch.Sequence, activity);
    }

    private async Task PublishStubAsync(IMqttClient client, int intervalSeconds, CancellationToken stoppingToken)
    {
        string topic = Topics.Telemetry(CircuitId);
        LogPublishing(topic, intervalSeconds);

        // Decision 0072: the stub's two fake devices were never registered, so Vpp.Fleet's
        // DeviceRegistry stayed permanently empty and every registry-gated view (pooling,
        // eligibility, the dashboard's Fleet/Pools table and most of its map) showed nothing no
        // matter how long the stub ran. Retained, because RegistrySubscriber subscribes after
        // connecting and Aspire does not order that connection ahead of this publish.
        await PublishRegistryAsync(client, stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            // PLAN-phase2.md 4's "pause": the sim's own clock stands still, nothing advances,
            // nothing is checked again until a short wait has passed.
            if (_control.Paused)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            using Activity? activity = Activity.StartActivity("publish telemetry batch");
            TelemetryBatch batch = NextBatch(intervalSeconds);

            // PLAN-phase2.md 4's "inject a comms outage": sim time keeps advancing - this batch
            // was genuinely computed - but nothing reaches the broker, so nothing reaches
            // Vpp.Ingest either. Decision 0060's closed-loop driver already catches up for free
            // from exactly this shape once a message does arrive again.
            if (!_control.CommsOutage)
            {
                activity?.SetTag("circuit.id", batch.CircuitId);
                activity?.SetTag("batch.sequence", batch.Sequence);
                activity?.SetTag("batch.readings", batch.Readings.Count);

                byte[] payload = Serialize(batch);

                MqttApplicationMessageBuilder messageBuilder = new MqttApplicationMessageBuilder()
                    .WithTopic(topic)
                    .WithPayload(payload)
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

                // Attach the trace context so ingest can continue this trace rather than start
                // its own. MQTT carries nothing like HTTP's traceparent header by itself.
                Dictionary<string, string> carrier = [];
                TraceContextCarrier.Inject(carrier);
                foreach (KeyValuePair<string, string> field in carrier)
                {
                    // The string overload is obsolete in MQTTnet 5; trace context is ASCII, and
                    // W3C traceparent is defined over US-ASCII, so the encoding is exact rather
                    // than lossy.
                    messageBuilder.WithUserProperty(
                        field.Key, new ReadOnlyMemory<byte>(Encoding.ASCII.GetBytes(field.Value)));
                }

                await RatedGridRun.PublishAsync(client, messageBuilder.Build(), stoppingToken).ConfigureAwait(false);

                RecordPublished(batch, activity);
                LogPublished(batch.Sequence, batch.CircuitId, batch.SimTimeSeconds);
                double speed = _control.SpeedMultiplier;
                ClockState clock = new()
                {
                    RunId = 1,
                    SimTimeSeconds = batch.SimTimeSeconds,
                    Mode = speed == 1 ? ClockMode.RealTime : ClockMode.Scaled,
                    SpeedMultiplier = speed,
                };
                await RatedGridRun.PublishAsync(client, new MqttApplicationMessageBuilder()
                    .WithTopic(Topics.Clock)
                    .WithPayload(Serialize(clock))
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .Build(), stoppingToken).ConfigureAwait(false);
            }

            try
            {
                double pacedSeconds = intervalSeconds / _control.SpeedMultiplier;
                await Task.Delay(TimeSpan.FromSeconds(pacedSeconds), stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Serializes in its own scope and copies the bytes out.
    /// <para>
    /// <see cref="PooledMessage"/> is a <c>ref struct</c>, so it cannot cross the <c>await</c> of
    /// an async publish - the compiler rejects it (CS4007), which is exactly the protection
    /// decision 0030 wanted. The consequence is honest and worth stating: on this path the pooled
    /// serializer buys nothing, because the payload must be copied to a heap array that outlives
    /// the await anyway. Pooling pays off where batches are built and measured synchronously
    /// (PLAN.md 1.11), not at the MQTT boundary.
    /// </para>
    /// </summary>
    private static byte[] Serialize(IMessage message)
    {
        using PooledMessage pooled = MessageSerializer.Serialize(message);
        return pooled.Span.ToArray();
    }

    /// <summary>
    /// The broker container may not accept connections when this service starts: Aspire starts
    /// resources concurrently, so retrying is the normal path rather than an error case.
    /// </summary>
    private async Task ConnectWithRetryAsync(
        IMqttClient client, MqttClientOptions options, string host, int port, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await client.ConnectAsync(options, ct).ConfigureAwait(false);
                LogConnected(host, port);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= MaxConnectAttempts)
                {
                    throw;
                }

                LogBrokerNotReady(host, port, attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Registers the stub's two fake devices once, before any telemetry: a facility nothing has a
    /// registry entry for has no eligibility answer at all (decision 0056), not a false one, so
    /// without this the dashboard's Fleet/Pools table and map stay empty regardless of how long
    /// the stub runs or which rules profile is active.
    /// <para>
    /// Device 1 is registered as a real <see cref="DeviceKind.Battery"/> - large enough
    /// (<see cref="StubBatteryMaxDischargeKw"/>) to clear <c>RtoBaaja2108</c>'s own
    /// <c>MinimumFacilityKw</c> (5 kW) - so it can actually become eligible under that profile.
    /// Device 2 is registered honestly as <see cref="DeviceKind.SolarPv"/>, matching what its
    /// reading already represents (decision 0001: it exports); standalone solar can never pass
    /// <c>FacilitySnapshot.DispatchableOnSignal</c> today regardless of profile (decision 0056's
    /// own documented modelling gap), so it is correctly, not accidentally, never eligible. Two
    /// facilities is still below <c>RtoBaaja2108</c>'s <c>MinimumAggregationFacilities</c> (2) once
    /// device 2 is excluded, so the pool that results is real but correctly not poolable - an
    /// honest answer, not a demo number inflated to look busier than two fake devices are.
    /// </para>
    /// </summary>
    private const float StubBatteryMaxDischargeKw = 5.5f;

    private static async Task PublishRegistryAsync(IMqttClient client, CancellationToken stoppingToken)
    {
        var registry = new Registry
        {
            RunId = 1,
            Homes =
            {
                new HomeInfo { HomeId = 1, TransformerId = 1, CircuitId = CircuitId, SubstationId = 1 },
                new HomeInfo { HomeId = 2, TransformerId = 1, CircuitId = CircuitId, SubstationId = 1 },
            },
            Devices =
            {
                new DeviceInfo
                {
                    DeviceId = 1,
                    HomeId = 1,
                    Kind = DeviceKind.Battery,
                    MaxChargeKw = StubBatteryMaxDischargeKw,
                    MaxDischargeKw = StubBatteryMaxDischargeKw,
                    CapacityKwh = 13.5,
                    ReserveFloorFraction = 0.1f,
                    Enrolled = true,
                    MaxEventsPerDay = 0,
                    MaxEventDurationSeconds = 14_400,
                },
                new DeviceInfo
                {
                    DeviceId = 2,
                    HomeId = 2,
                    Kind = DeviceKind.SolarPv,
                    MaxChargeKw = 0f,
                    MaxDischargeKw = 2.25f,
                    CapacityKwh = 0,
                    ReserveFloorFraction = 0f,
                    Enrolled = true,
                    MaxEventsPerDay = 0,
                    MaxEventDurationSeconds = 0,
                },
            },
        };

        await RatedGridRun.PublishAsync(client, BuildRegistryMessage(registry), stoppingToken).ConfigureAwait(false);
    }

    private static MqttApplicationMessage BuildRegistryMessage(Registry registry) =>
        new MqttApplicationMessageBuilder()
            .WithTopic(Topics.Registry)
            .WithPayload(Serialize(registry))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(true)
            .Build();

    private TelemetryBatch NextBatch(int intervalSeconds)
    {
        _sequence++;
        _simTimeSeconds += intervalSeconds;

        var batch = new TelemetryBatch
        {
            CircuitId = CircuitId,
            Sequence = _sequence,
            SimTimeSeconds = _simTimeSeconds,
        };

        // Two fake devices. Signs follow decision 0001: the battery draws, the PV exports.
        batch.Readings.Add(new DeviceReading
        {
            DeviceId = 1,
            SimTimeSeconds = _simTimeSeconds,
            PowerKw = 3.5f,
            StateOfChargeFraction = 0.6f,
            IsHeartbeat = true,
        });
        batch.Readings.Add(new DeviceReading
        {
            DeviceId = 2,
            SimTimeSeconds = _simTimeSeconds,
            PowerKw = -2.25f,
            IsHeartbeat = true,
        });

        return batch;
    }

    // Source-generated logging: CA1848 is an error under latest-all, and these are on a path that
    // runs every interval.
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Publishing telemetry to {Topic} every {IntervalSeconds}s")]
    private partial void LogPublishing(string topic, int intervalSeconds);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Published batch {Sequence} for circuit {CircuitId} at sim time {SimTimeSeconds}s")]
    private partial void LogPublished(ulong sequence, uint circuitId, long simTimeSeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Publishing city telemetry and meters with {Engine}. Grid ratings loaded: {HasGrid}")]
    private partial void LogCityMode(ScenarioEngine engine, bool hasGrid);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Scenario complete at sim time {SimTimeSeconds}s. Still serving status; the run will not advance further.")]
    private partial void LogHoldingCompletedRun(long simTimeSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MQTT publish unavailable. Retrying with {Pending} messages still pending.")]
    private partial void LogRetryPending(int pending, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopped with {Pending} unacknowledged city messages.")]
    private partial void LogStoppedWithPending(int pending);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignored invalid, retained, or misrouted dispatch.")]
    private partial void LogInvalidDispatch();
}
