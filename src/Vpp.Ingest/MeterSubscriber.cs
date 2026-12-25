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
using Vpp.Ingest.Pipeline;
using Vpp.Ingest.Storage;

namespace Vpp.Ingest;

/// <summary>
/// Subscribes to simulated meter data: the settlement path, kept entirely separate from <see
/// cref="TelemetrySubscriber"/>'s operational path per decision 0053 - its own topic
/// (<c>sim/+/meters</c>), its own message type (<c>MeterBatch</c>, never report-by-exception per
/// decision 0009), its own channel, its own <see cref="GapDetector"/> (0048 keeps telemetry and
/// meter sequences independent per circuit).
/// </summary>
internal sealed partial class MeterSubscriber : BackgroundService
{
    private static readonly ActivitySource Activity = new(TelemetryNames.VppActivitySource);
    private static readonly Stage HandleStage = StageTimings.Stage("meter batch/whole");
    private static readonly Stage DecodeStage = StageTimings.Stage("meter batch/decode");
    private static readonly Stage FullQueueStage = StageTimings.Stage("meter batch/wait for a full database queue");
    private static readonly Meter Meter = new(TelemetryNames.VppMeter);

    private static readonly Counter<long> BatchesReceived =
        Meter.CreateCounter<long>("vpp.meters.batches_received", "batches", "Meter batches received");
    private static readonly Counter<long> IntervalsReceived =
        Meter.CreateCounter<long>("vpp.meters.intervals_received", "intervals", "Meter intervals received");
    private static readonly Counter<long> MalformedPayloads =
        Meter.CreateCounter<long>("vpp.meters.malformed_payloads", "payloads", "Payloads that failed to parse");
    private static readonly Counter<long> SequenceGaps =
        Meter.CreateCounter<long>("vpp.meters.sequence_gaps", "gaps", "Meter batches skipped, per decision 0053's GapDetector");
    private static readonly Counter<long> MissingBatches =
        Meter.CreateCounter<long>("vpp.meters.missing_batches", "batches", "Meter batches never received, summed across detected gaps");
    private static readonly Counter<long> DuplicateBatches =
        Meter.CreateCounter<long>("vpp.meters.duplicate_batches", "batches", "Meter batches delivered more than once");
    private static readonly Counter<long> OutOfOrderBatches =
        Meter.CreateCounter<long>("vpp.meters.out_of_order_batches", "batches", "Meter batches that arrived late but new");

    private const string MeterWildcard = "sim/+/meters";

    private readonly ILogger<MeterSubscriber> _logger;
    private readonly IConfiguration _config;
    private readonly IngestChannel<MeterIntervalRow> _channel;
    private readonly HomeMapState? _mapState;
    private readonly IngestReadiness? _readiness;
    private readonly IngestProgressTracker? _progress;
    private readonly GapDetector _gapDetector = new();
    private CancellationToken _stoppingToken;

    public MeterSubscriber(
        ILogger<MeterSubscriber> logger, IConfiguration config, IngestChannel<MeterIntervalRow> channel,
        HomeMapState? mapState = null, IngestReadiness? readiness = null,
        IngestProgressTracker? progress = null)
    {
        _logger = logger;
        _config = config;
        _channel = channel;
        _mapState = mapState;
        _readiness = readiness;
        _progress = progress;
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
            _progress?.MetersDisconnected();
            return Task.CompletedTask;
        };

        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"vpp-ingest-meters-{Environment.ProcessId}")
            .WithCleanSession()
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        await MqttConnection.ConnectWithRetryAsync(
            client, options, host, port, LogConnected, LogBrokerNotReady, stoppingToken)
            .ConfigureAwait(false);

        MqttClientSubscribeResult subscription = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(MeterWildcard, MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            stoppingToken).ConfigureAwait(false);

        _readiness?.MarkSubscribed(MeterWildcard, client, subscription);
        LogSubscribed(MeterWildcard);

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
        PropagationContext parent = ExtractParent(args.ApplicationMessage);
        using Activity? activity = Activity.StartActivity(
            "receive meter batch", ActivityKind.Consumer, parent.ActivityContext);

        string topic = args.ApplicationMessage.Topic;

        if (!Topics.TryParse(topic, out TopicKind kind, out uint circuitId) || kind != TopicKind.Meters)
        {
            MalformedPayloads.Add(1);
            LogUnexpectedTopic(topic);
            return;
        }

        StageScope decoding = DecodeStage.Measure();
        ReadOnlySequence<byte> sequence = args.ApplicationMessage.Payload;
        ReadOnlySpan<byte> payload = sequence.IsSingleSegment
            ? sequence.FirstSpan
            : BuffersExtensions.ToArray(in sequence);

        if (!MessageSerializer.TryParse(MeterBatch.Parser, payload, out MeterBatch? batch) || batch is null)
        {
            MalformedPayloads.Add(1);
            LogMalformed(topic, payload.Length);
            return;
        }

        decoding.Dispose();
        activity?.SetTag("circuit.id", circuitId);
        activity?.SetTag("batch.sequence", batch.Sequence);
        activity?.SetTag("batch.intervals", batch.Intervals.Count);

        BatchesReceived.Add(1);
        IntervalsReceived.Add(batch.Intervals.Count);

        RecordGapOutcome(circuitId, batch.Sequence);

        foreach (MeterInterval interval in batch.Intervals)
        {
            _mapState?.Record(interval);
            ValueTask queued = _channel.WriteAsync(
                new MeterIntervalRow(
                    interval.HomeId,
                    circuitId,
                    interval.IntervalStartSeconds,
                    interval.IntervalDurationSeconds,
                    interval.ImportKwh,
                    interval.ExportKwh),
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

        _progress?.MetersProcessed(batch.SimTimeSeconds);
        LogReceived(batch.Sequence, circuitId, batch.Intervals.Count, batch.SimTimeSeconds);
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
        Message = "Received meter batch {Sequence} from circuit {CircuitId}: {IntervalCount} intervals at sim time {SimTimeSeconds}s")]
    private partial void LogReceived(
        ulong sequence, uint circuitId, int intervalCount, long simTimeSeconds);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Unexpected topic {Topic} delivered to the meter subscription")]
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
