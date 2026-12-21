using System.Buffers;
using System.Diagnostics.Metrics;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using ServiceDefaults;
using Vpp.Dispatch;

namespace Vpp.Ingest;

/// <summary>
/// Subscribes to every circuit's <c>DispatchAck</c> and feeds <see cref="EventHistory"/> -
/// decision 0055's reactive half: occupant override is only ever discovered this way, by actually
/// dispatching a device and seeing whether it comes back rejected.
/// </summary>
internal sealed partial class AckSubscriber : BackgroundService
{
    private static readonly Meter Meter = new(TelemetryNames.VppMeter);

    private static readonly Counter<long> AcksReceived =
        Meter.CreateCounter<long>("vpp.dispatch.acks_received", "acks", "Dispatch acknowledgements received");
    private static readonly Counter<long> OptOutsRecorded =
        Meter.CreateCounter<long>("vpp.dispatch.opt_outs_recorded", "devices", "Devices newly recorded as opted out");
    private static readonly Counter<long> MalformedPayloads =
        Meter.CreateCounter<long>("vpp.dispatch.malformed_ack_payloads", "payloads", "Ack payloads that failed to parse");

    private const string AckWildcard = "sim/+/acks";

    private readonly ILogger<AckSubscriber> _logger;
    private readonly IConfiguration _config;
    private readonly EventHistory _history;
    private readonly IngestReadiness? _readiness;

    public AckSubscriber(ILogger<AckSubscriber> logger, IConfiguration config, EventHistory history,
        IngestReadiness? readiness = null)
    {
        _logger = logger;
        _config = config;
        _history = history;
        _readiness = readiness;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string host = _config["MQTT_BROKER_HOST"] ?? "localhost";
        int port = int.TryParse(_config["MQTT_BROKER_PORT"], out int p) ? p : 1883;

        var factory = new MqttClientFactory();
        using IMqttClient client = factory.CreateMqttClient();

        client.ApplicationMessageReceivedAsync += OnMessageAsync;

        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"vpp-ingest-acks-{Environment.ProcessId}")
            .WithCleanSession()
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        await MqttConnection.ConnectWithRetryAsync(
            client, options, host, port, LogConnected, LogBrokerNotReady, stoppingToken)
            .ConfigureAwait(false);

        MqttClientSubscribeResult subscription = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(AckWildcard, MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            stoppingToken).ConfigureAwait(false);

        _readiness?.MarkSubscribed(AckWildcard, client, subscription);
        LogSubscribed(AckWildcard);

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

    private Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        string topic = args.ApplicationMessage.Topic;
        if (!Topics.TryParse(topic, out TopicKind kind, out _) || kind != TopicKind.Acks)
        {
            MalformedPayloads.Add(1);
            LogUnexpectedTopic(topic);
            return Task.CompletedTask;
        }

        ReadOnlySequence<byte> sequence = args.ApplicationMessage.Payload;
        ReadOnlySpan<byte> payload = sequence.IsSingleSegment
            ? sequence.FirstSpan
            : BuffersExtensions.ToArray(in sequence);

        if (!MessageSerializer.TryParse(DispatchAck.Parser, payload, out DispatchAck? ack) || ack is null)
        {
            MalformedPayloads.Add(1);
            LogMalformed(topic, payload.Length);
            return Task.CompletedTask;
        }

        AcksReceived.Add(1);
        _history.RecordAcknowledgement(ack);

        if (ack.Result == DispatchResult.RejectedOccupantOverride)
        {
            _history.RecordOptOut(ack.DeviceId, ack.SimTimeSeconds);
            OptOutsRecorded.Add(1);
            LogOptOut(ack.DeviceId, ack.SimTimeSeconds);
        }

        LogReceived(ack.CommandId, ack.DeviceId, ack.Result);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Subscribed to {TopicFilter}")]
    private partial void LogSubscribed(string topicFilter);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Ack for command {CommandId} from device {DeviceId}: {Result}")]
    private partial void LogReceived(ulong commandId, uint deviceId, DispatchResult result);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Device {DeviceId} opted out (occupant override) as of sim time {SimTimeSeconds}s")]
    private partial void LogOptOut(uint deviceId, long simTimeSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unexpected topic {Topic} delivered to the ack subscription")]
    private partial void LogUnexpectedTopic(string topic);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Malformed payload on {Topic} ({ByteCount} bytes); dropped")]
    private partial void LogMalformed(string topic, int byteCount);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
