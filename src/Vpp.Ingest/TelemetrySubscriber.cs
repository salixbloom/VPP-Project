using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using OpenTelemetry.Context.Propagation;
using ServiceDefaults;
using Vpp.Fleet;
using Vpp.Ingest.Pipeline;
using Vpp.Ingest.Storage;

namespace Vpp.Ingest;

/// <summary>
/// Subscribes to simulated telemetry, the VPP side of operational telemetry (<c>PLAN.md</c> 0.6,
/// 2.1): MQTT messages and protobuf bytes only, nothing from the simulation assemblies.
/// <para>
/// Record 0033 permits the <c>ServiceDefaults</c> reference; the simulation assemblies remain
/// forbidden, which is why this class reconstructs state from messages rather than reading it.
/// </para>
/// <para>
/// <see cref="IngestState"/> keeps the 0.6 in-memory counters the end-to-end test reads over
/// <c>/stats</c>; decision 0053 adds the durable path alongside it rather than replacing it -
/// enqueueing onto <paramref name="channel"/> (see constructor) for <see
/// cref="TelemetryWriterService"/> to batch-write to TimescaleDB, plus this stream's own
/// <see cref="GapDetector"/> (not shared with <c>MeterSubscriber</c>'s - decision 0048 keeps
/// telemetry and meter sequences independent per circuit).
/// </para>
/// </summary>
internal sealed partial class TelemetrySubscriber : BackgroundService
{
    private static readonly ActivitySource Activity = new(TelemetryNames.VppActivitySource);
    private static readonly Stage HandleStage = StageTimings.Stage("telemetry batch/whole");
    private static readonly Stage DecodeStage = StageTimings.Stage("telemetry batch/decode");
    private static readonly Stage FullQueueStage = StageTimings.Stage("telemetry batch/wait for a full database queue");
    private static readonly Meter Meter = new(TelemetryNames.VppMeter);

    private static readonly Counter<long> BatchesReceived =
        Meter.CreateCounter<long>("vpp.batches_received", "batches", "Telemetry batches received");
    private static readonly Counter<long> ReadingsReceived =
        Meter.CreateCounter<long>("vpp.readings_received", "readings", "Device readings received");
    private static readonly Counter<long> MalformedPayloads =
        Meter.CreateCounter<long>("vpp.malformed_payloads", "payloads", "Payloads that failed to parse");
    private static readonly Counter<long> SequenceGaps =
        Meter.CreateCounter<long>("vpp.telemetry.sequence_gaps", "gaps", "Telemetry batches skipped, per decision 0053's GapDetector");
    private static readonly Counter<long> MissingBatches =
        Meter.CreateCounter<long>("vpp.telemetry.missing_batches", "batches", "Telemetry batches never received, summed across detected gaps");
    private static readonly Counter<long> DuplicateBatches =
        Meter.CreateCounter<long>("vpp.telemetry.duplicate_batches", "batches", "Telemetry batches delivered more than once");
    private static readonly Counter<long> OutOfOrderBatches =
        Meter.CreateCounter<long>("vpp.telemetry.out_of_order_batches", "batches", "Telemetry batches that arrived late but new");

    /// <summary>Subscribes to every circuit's telemetry: ingest does not know how many exist.</summary>
    private const string TelemetryWildcard = "sim/+/telemetry";

    private readonly ILogger<TelemetrySubscriber> _logger;
    private readonly IConfiguration _config;
    private readonly IngestState _state;
    private readonly IngestChannel<DeviceReadingRow> _channel;
    private readonly FleetState _fleetState;
    private readonly IngestReadiness? _readiness;
    private readonly IngestProgressTracker? _progress;
    private readonly ReadingSelector? _selector;
    private readonly BatteryCallMeter? _callMeter;
    private readonly GapDetector _gapDetector = new();

    // Set once at the top of ExecuteAsync. MqttApplicationMessageReceivedEventArgs carries no
    // cancellation token of its own, and the channel write inside OnMessageAsync (the
    // backpressure point) still needs one tied to the service's own lifetime rather than running
    // unbounded.
    private CancellationToken _stoppingToken;

    public TelemetrySubscriber(
        ILogger<TelemetrySubscriber> logger,
        IConfiguration config,
        IngestState state,
        IngestChannel<DeviceReadingRow> channel,
        FleetState fleetState, IngestReadiness? readiness = null,
        IngestProgressTracker? progress = null, ReadingSelector? selector = null, BatteryCallMeter? callMeter = null)
    {
        _logger = logger;
        _config = config;
        _state = state;
        _channel = channel;
        _fleetState = fleetState;
        _readiness = readiness;
        _progress = progress;
        _selector = selector;
        _callMeter = callMeter;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        string host = _config["MQTT_BROKER_HOST"] ?? "localhost";
        int port = int.TryParse(_config["MQTT_BROKER_PORT"], out int p) ? p : 1883;

        var factory = new MqttClientFactory();
        using IMqttClient client = factory.CreateMqttClient();

        client.ApplicationMessageReceivedAsync += OnMessageAsync;
        client.DisconnectedAsync += _ =>
        {
            _progress?.TelemetryDisconnected();
            return Task.CompletedTask;
        };

        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"vpp-ingest-{Environment.ProcessId}")
            .WithCleanSession()
            // Must match the publisher: user properties carrying the trace context are an MQTT 5
            // feature.
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        await MqttConnection.ConnectWithRetryAsync(
            client, options, host, port, LogConnected, LogBrokerNotReady, stoppingToken)
            .ConfigureAwait(false);

        MqttClientSubscribeResult subscription = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(TelemetryWildcard, MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            stoppingToken).ConfigureAwait(false);

        _readiness?.MarkSubscribed(TelemetryWildcard, client, subscription);
        LogSubscribed(TelemetryWildcard);

        // Nothing more to do on this thread: delivery happens on the client's callback. Waiting on
        // the stop token keeps the service alive without a polling loop.
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }

        if (client.IsConnected)
        {
            await client.DisconnectAsync(cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private async Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        using StageScope handling = HandleStage.Measure();
        // Continue the publisher's trace rather than starting a new one. The context arrives in
        // MQTT 5 user properties because the publisher put it there - nothing about MQTT does this
        // on its own, unlike HTTP where instrumentation reads traceparent from the headers.
        PropagationContext parent = ExtractParent(args.ApplicationMessage);

        using Activity? activity = Activity.StartActivity(
            "receive telemetry batch", ActivityKind.Consumer, parent.ActivityContext);

        string topic = args.ApplicationMessage.Topic;

        if (!Topics.TryParse(topic, out TopicKind kind, out uint circuitId)
            || kind != TopicKind.Telemetry)
        {
            // The broker only sends what was subscribed, so this means the topic layout and the
            // parser disagree - a bug, not bad input.
            MalformedPayloads.Add(1);
            LogUnexpectedTopic(topic);
            return;
        }

        StageScope decoding = DecodeStage.Measure();
        ReadOnlySequence<byte> sequence = args.ApplicationMessage.Payload;
        ReadOnlySpan<byte> payload = sequence.IsSingleSegment
            ? sequence.FirstSpan
            : BuffersExtensions.ToArray(in sequence);

        if (!MessageSerializer.TryParse(TelemetryBatch.Parser, payload, out TelemetryBatch? batch)
            || batch is null)
        {
            // TryParse rather than Parse: a malformed payload is something a real deployment sees
            // (a half-written retained message, a mismatched schema), and it must not kill ingest.
            MalformedPayloads.Add(1);
            LogMalformed(topic, payload.Length);
            return;
        }

        decoding.Dispose();
        activity?.SetTag("circuit.id", circuitId);
        activity?.SetTag("batch.sequence", batch.Sequence);
        activity?.SetTag("batch.readings", batch.Readings.Count);

        BatchesReceived.Add(1);
        ReadingsReceived.Add(batch.Readings.Count);
        _state.Record(circuitId, batch, activity);

        RecordGapOutcome(circuitId, batch.Sequence);

        foreach (DeviceReading reading in batch.Readings)
        {
            // Live, in-memory and immediate - unlike the channel write below, this never waits on
            // backpressure, since decision 0054's fleet state is meant to reflect "right now."
            _fleetState.Record(reading);
            _callMeter?.Observe(reading.DeviceId, reading.SimTimeSeconds, reading.PowerKw);
            if (_selector?.ShouldStore(reading, circuitId) == false)
            {
                continue;
            }

            // Backpressure lives here: a full channel makes this await wait rather than drop the
            // reading or buffer it unboundedly (decision 0053).
            ValueTask queued = _channel.WriteAsync(
                new DeviceReadingRow(
                    reading.DeviceId,
                    circuitId,
                    reading.SimTimeSeconds,
                    reading.PowerKw,
                    reading.StateOfChargeFraction,
                    reading.TemperatureC,
                    reading.IsHeartbeat,
                    reading.UnderDispatch),
                _stoppingToken);
            if (queued.IsCompletedSuccessfully)
            {
                await queued.ConfigureAwait(false);
                continue;
            }

            using (FullQueueStage.Measure())
            {
                await queued.ConfigureAwait(false);
            }
        }

        _progress?.TelemetryProcessed(batch.SimTimeSeconds);
        LogReceived(batch.Sequence, circuitId, batch.Readings.Count, batch.SimTimeSeconds);
    }

    private void RecordGapOutcome(uint circuitId, ulong sequence)
    {
        switch (_gapDetector.Observe(circuitId, sequence, out ulong missing))
        {
            case SequenceOutcome.Gap:
                SequenceGaps.Add(1);
                MissingBatches.Add((long)missing);
                LogGap(circuitId, sequence, missing);
                break;
            case SequenceOutcome.Duplicate:
                DuplicateBatches.Add(1);
                break;
            case SequenceOutcome.OutOfOrder:
                OutOfOrderBatches.Add(1);
                break;
            case SequenceOutcome.Normal:
            default:
                break;
        }
    }

    /// <summary>
    /// Reads the W3C trace context out of the message's user properties. Returns a default context
    /// when there are none, which makes the receive a root activity - the degradation path for a
    /// publisher that is not instrumented, or an MQTT 3.1.1 broker path where user properties do
    /// not survive.
    /// </summary>
    private static PropagationContext ExtractParent(MqttApplicationMessage message)
    {
        if (message.UserProperties is not { Count: > 0 } properties)
        {
            return default;
        }

        Dictionary<string, string> carrier = new(properties.Count, StringComparer.Ordinal);
        foreach (MqttUserProperty property in properties)
        {
            carrier[property.Name] = property.ReadValueAsString();
        }

        return TraceContextCarrier.Extract(carrier);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Subscribed to {TopicFilter}")]
    private partial void LogSubscribed(string topicFilter);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Received batch {Sequence} from circuit {CircuitId}: {ReadingCount} readings at sim time {SimTimeSeconds}s")]
    private partial void LogReceived(
        ulong sequence, uint circuitId, int readingCount, long simTimeSeconds);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Unexpected topic {Topic} delivered to the telemetry subscription")]
    private partial void LogUnexpectedTopic(string topic);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Malformed payload on {Topic} ({ByteCount} bytes); dropped")]
    private partial void LogMalformed(string topic, int byteCount);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Gap on circuit {CircuitId}: sequence {Sequence} arrived, {Missing} batch(es) never seen")]
    private partial void LogGap(uint circuitId, ulong sequence, ulong missing);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
