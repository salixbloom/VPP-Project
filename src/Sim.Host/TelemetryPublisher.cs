using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;
using ServiceDefaults;

namespace Sim.Host;

/// <summary>
/// Runs a city when configured and otherwise publishes the Phase 0.6 stub (<see cref="StubTelemetry"/>).
/// </summary>
internal sealed partial class TelemetryPublisher : BackgroundService
{
    private static readonly ActivitySource Activity = new(TelemetryNames.SimActivitySource);
    private static readonly Stage WaitForVppStage = StageTimings.Stage("step/4 wait for the VPP");
    private static readonly Stage PaceStage = StageTimings.Stage("step/5 hold the chosen speed");
    private static readonly Meter Meter = new(TelemetryNames.SimMeter);
    private static readonly Counter<long> BatchesPublished =
        Meter.CreateCounter<long>("sim.batches_published", "batches", "Telemetry batches published");

    private const string DispatchWildcard = "vpp/dispatch/+";
    private static readonly TimeSpan BacklogPoll = TimeSpan.FromMilliseconds(5);

    private readonly ILogger<TelemetryPublisher> _logger;
    private readonly IConfiguration _config;
    private readonly PublishLog _log;
    private readonly PublishLag _lag;
    private readonly SimulationMetrics _metrics;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly SimControlState _control;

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

        using BrokerConnection broker = new(host, port, _logger);
        await broker.ConnectWithRetryAsync(stoppingToken).ConfigureAwait(false);

        if (city is null)
        {
            StubTelemetry stub = new(broker, _control, Activity, RecordPublished, _logger);
            await stub.PublishAsync(intervalSeconds, stoppingToken).ConfigureAwait(false);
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
            await PublishCityAsync(city, broker, stoppingToken).ConfigureAwait(false);
        }

        if (broker.Client.IsConnected)
        {
            await broker.Client.DisconnectAsync(cancellationToken: CancellationToken.None)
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

    private async Task PublishCityAsync(CityRun city, BrokerConnection broker, CancellationToken stoppingToken)
    {
        IMqttClient client = broker.Client;
        VppBacklog backlog = new(city.State.City.CircuitCount, TimeProvider.System);
        client.ApplicationMessageReceivedAsync += args => HandleMessageAsync(city, backlog, args.ApplicationMessage);
        bool subscribed = false;
        StepPacer pacer = new(TimeProvider.System);
        MqttApplicationMessage registryMessage = BrokerConnection.CreateMessage(
            Topics.Registry, CityRegistry.Build(city.State.City, city.RunId, city.Placement)).WithRetainFlag(true).Build();

        async Task Send(MqttApplicationMessage message, CancellationToken token)
        {
            await broker.PublishAsync(message, token).ConfigureAwait(false);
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
                    await Task.Delay(SimControlState.PausePoll, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    if (!client.IsConnected)
                    {
                        subscribed = false;
                        await broker.ConnectWithRetryAsync(stoppingToken).ConfigureAwait(false);
                    }

                    if (!subscribed)
                    {
                        await broker.PublishAsync(registryMessage, stoppingToken).ConfigureAwait(false);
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
