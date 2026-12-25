using System.Buffers;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using ServiceDefaults;

namespace Vpp.Ingest;

/// <summary>
/// Subscribes to <c>sim/clock</c> and keeps <see cref="ClockTracker"/> current. No gap detection
/// and no channel - the clock is a single always-current value (decision 0054), not an
/// accumulating stream.
/// </summary>
internal sealed partial class ClockSubscriber : BackgroundService
{
    private readonly ILogger<ClockSubscriber> _logger;
    private readonly IConfiguration _config;
    private readonly ClockTracker _clock;
    private readonly IngestReadiness? _readiness;

    public ClockSubscriber(ILogger<ClockSubscriber> logger, IConfiguration config, ClockTracker clock,
        IngestReadiness? readiness = null)
    {
        _logger = logger;
        _config = config;
        _clock = clock;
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
            .WithClientId($"vpp-ingest-clock-{Environment.ProcessId}")
            .WithCleanSession()
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        await MqttConnection.ConnectWithRetryAsync(
            client, options, host, port, LogConnected, LogBrokerNotReady, stoppingToken)
            .ConfigureAwait(false);

        MqttClientSubscribeResult subscription = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(Topics.Clock, MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            stoppingToken).ConfigureAwait(false);

        _readiness?.MarkSubscribed(Topics.Clock, client, subscription);
        LogSubscribed(Topics.Clock);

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

    // Includes the forecast and the scheduled calls, which run when the clock moves.
    private static readonly Stage AdvanceStage = StageTimings.Stage("clock/forecast and scheduled calls");

    private Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        ReadOnlySequence<byte> sequence = args.ApplicationMessage.Payload;
        ReadOnlySpan<byte> payload = sequence.IsSingleSegment
            ? sequence.FirstSpan
            : BuffersExtensions.ToArray(in sequence);

        if (!MessageSerializer.TryParse(ClockState.Parser, payload, out ClockState? state) || state is null)
        {
            LogMalformed(payload.Length);
            return Task.CompletedTask;
        }

        using (AdvanceStage.Measure())
        {
            _clock.Advance(state.SimTimeSeconds);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Subscribed to {TopicFilter}")]
    private partial void LogSubscribed(string topicFilter);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Malformed clock payload ({ByteCount} bytes); dropped")]
    private partial void LogMalformed(int byteCount);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
