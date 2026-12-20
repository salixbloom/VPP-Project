using Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using Vpp.Dispatch;
using Vpp.Pooling;
using Vpp.Rules;

namespace Vpp.Ingest;

/// <summary>
/// The outcome of attempting to dispatch a target against one circuit's pool - decision 0060.
/// </summary>
/// <param name="Attempted">
/// Whether any device was actually tried. <c>false</c> means the whole pool was refused before
/// that - no eligible device on the circuit, an ineligible aggregation, or a utility veto
/// (decision 0059's <c>CircuitConstrained</c>) - in which case <see cref="Result"/> is null.
/// </param>
/// <param name="RefusalReason">Why the pool itself was refused, or null if <see cref="Attempted"/>.</param>
/// <param name="Result">The per-device split and outcomes, or null if never attempted.</param>
internal readonly record struct PoolDispatchAttempt(
    bool Attempted, string? RefusalReason, DispatchTargetResult? Result);

/// <summary>
/// Owns the one long-lived MQTT connection used to publish <c>DispatchCommand</c>s, and exposes
/// <see cref="DispatchAsync"/> as the "scripted test driver" PLAN-phase2.md asks for at this
/// phase (decision 0055) - <c>Vpp.Ingest</c>'s <c>POST /dispatch</c> endpoint calls it directly.
/// </summary>
internal sealed partial class DispatchPublisherService : BackgroundService
{
    private readonly ILogger<DispatchPublisherService> _logger;
    private readonly IConfiguration _config;
    private readonly Dispatcher _dispatcher;
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IMqttClient? _client;

    public DispatchPublisherService(
        ILogger<DispatchPublisherService> logger, IConfiguration config, Dispatcher dispatcher)
    {
        _logger = logger;
        _config = config;
        _dispatcher = dispatcher;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string host = _config["MQTT_BROKER_HOST"] ?? "localhost";
        int port = int.TryParse(_config["MQTT_BROKER_PORT"], out int p) ? p : 1883;

        var factory = new MqttClientFactory();
        _client = factory.CreateMqttClient();

        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"vpp-ingest-dispatch-{Environment.ProcessId}")
            .WithCleanSession()
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        await MqttConnection.ConnectWithRetryAsync(
            _client, options, host, port, LogConnected, LogBrokerNotReady, stoppingToken)
            .ConfigureAwait(false);

        _connected.TrySetResult();

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }

        if (_client.IsConnected)
        {
            await _client.DisconnectAsync(cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Unlike the other subscribers, whose <c>IMqttClient</c> is a local <c>using</c> inside
    /// <see cref="ExecuteAsync"/>, this one must outlive that method as a field so
    /// <see cref="DispatchAsync"/> - called from the HTTP endpoint, not from the background loop -
    /// can publish through it. CA2213 (and simple correctness) requires disposing it here instead.
    /// </summary>
    public override void Dispose()
    {
        _client?.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Validates and publishes a dispatch request. Waits for the connection to be ready rather
    /// than failing a request that arrives before this service has finished connecting.
    /// </summary>
    public async Task<IReadOnlyList<DispatchOutcome>> DispatchAsync(
        IReadOnlyList<uint> deviceIds,
        float setpointKw,
        long startTimeSeconds,
        uint durationSeconds,
        CancellationToken cancellationToken)
    {
        await _connected.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<DispatchOutcome> outcomes =
            _dispatcher.Dispatch(deviceIds, setpointKw, startTimeSeconds, durationSeconds);

        await PublishAsync(outcomes, cancellationToken).ConfigureAwait(false);

        return outcomes;
    }

    /// <summary>
    /// Decision 0058's aggregate surface: "deliver X kW from this pool" rather than naming each
    /// device's own setpoint. <see cref="Dispatcher.DispatchTarget"/> does the splitting and
    /// backfilling; this only publishes whatever it decided to commit to.
    /// </summary>
    public async Task<DispatchTargetResult> DispatchTargetAsync(
        IReadOnlyList<uint> candidateDeviceIds,
        float targetKw,
        long startTimeSeconds,
        uint durationSeconds,
        CancellationToken cancellationToken)
    {
        await _connected.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        DispatchTargetResult result =
            _dispatcher.DispatchTarget(candidateDeviceIds, targetKw, startTimeSeconds, durationSeconds);

        await PublishAsync(result.Outcomes, cancellationToken).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Decision 0060: the one place that decides whether a circuit's pool may be dispatched at
    /// all, shared by <c>POST /dispatch/pool/{circuitId}</c> and <see cref="ClosedLoopDriver"/> so
    /// the two callers cannot drift into checking "poolable" differently.
    /// </summary>
    public async Task<PoolDispatchAttempt> DispatchToPoolAsync(
        uint circuitId,
        float targetKw,
        long startTimeSeconds,
        uint durationSeconds,
        PoolingEngine poolingEngine,
        RulesProfile profile,
        long nowSimTimeSeconds,
        CancellationToken cancellationToken)
    {
        Pool? pool = poolingEngine.BuildPools(nowSimTimeSeconds, profile)
            .Where(p => p.CircuitId == circuitId)
            .Select(p => (Pool?)p)
            .FirstOrDefault();

        if (pool is null)
        {
            return new PoolDispatchAttempt(false, "NoEligibleDeviceOnCircuit", null);
        }

        if (!pool.Value.IsPoolable)
        {
            string reason = pool.Value.CircuitConstrained ? "CircuitConstrained" : "AggregationIneligible";
            if (pool.Value.CircuitConstrained)
            {
                LogPoolConstraintVeto(circuitId, targetKw);
            }

            return new PoolDispatchAttempt(false, reason, null);
        }

        DispatchTargetResult result = await DispatchTargetAsync(
            pool.Value.DeviceIds, targetKw, startTimeSeconds, durationSeconds, cancellationToken)
            .ConfigureAwait(false);

        return new PoolDispatchAttempt(true, null, result);
    }

    private async Task PublishAsync(IReadOnlyList<DispatchOutcome> outcomes, CancellationToken cancellationToken)
    {
        foreach (DispatchOutcome outcome in outcomes)
        {
            if (outcome.Command is null)
            {
                // PLAN-phase2.md 2.7 (decision 0059): logged on its own, distinct from an ordinary
                // enrollment denial - a utility veto is the one denial reason an owner's own terms
                // cannot override, and the plan asks for it logged with its reason specifically.
                if (outcome.Denial == DenialReason.CircuitConstrained)
                {
                    LogUtilityVeto(outcome.DeviceId, _dispatcher.CircuitFor(outcome.DeviceId));
                }

                continue;
            }

            uint? circuit = _dispatcher.CircuitFor(outcome.DeviceId);
            if (circuit is null)
            {
                LogUnaddressable(outcome.DeviceId);
                continue;
            }

            byte[] payload;
            using (PooledMessage pooled = MessageSerializer.Serialize(outcome.Command))
            {
                payload = pooled.Span.ToArray();
            }

            await _client!.PublishAsync(
                new MqttApplicationMessageBuilder()
                    .WithTopic(Topics.Dispatch(circuit.Value))
                    .WithPayload(payload)
                    .Build(),
                cancellationToken).ConfigureAwait(false);

            LogPublished(outcome.Command.CommandId, outcome.DeviceId, circuit.Value);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Published command {CommandId} for device {DeviceId} on circuit {CircuitId}")]
    private partial void LogPublished(ulong commandId, uint deviceId, uint circuitId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Device {DeviceId} passed validation but has no known circuit; command not published")]
    private partial void LogUnaddressable(uint deviceId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Utility veto: device {DeviceId} on circuit {CircuitId} refused - its circuit is under a GridConstraint")]
    private partial void LogUtilityVeto(uint deviceId, uint? circuitId);

    /// <summary>
    /// Decision 0059: the whole-pool veto <c>POST /dispatch/pool/{circuitId}</c> issues before
    /// trying any device at all, logged from there rather than duplicated as a second
    /// <c>[LoggerMessage]</c> partial class just for a top-level <c>Program.cs</c> endpoint.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Utility veto: pool dispatch on circuit {CircuitId} refused for {TargetKw} kW - circuit is under a GridConstraint")]
    public partial void LogPoolConstraintVeto(uint circuitId, float targetKw);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
