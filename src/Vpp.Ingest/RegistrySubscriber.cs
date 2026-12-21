using System.Buffers;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Vpp.Fleet;

namespace Vpp.Ingest;

/// <summary>
/// Subscribes to <c>sim/registry</c> and loads it into <see cref="DeviceRegistry"/>. Published
/// once per run (decision 0054), so this has no gap detection of its own - a second message
/// simply means a new run, which <see cref="DeviceRegistry.Load"/> already treats as a wholesale
/// replacement.
/// </summary>
internal sealed partial class RegistrySubscriber : BackgroundService
{
    private readonly ILogger<RegistrySubscriber> _logger;
    private readonly IConfiguration _config;
    private readonly DeviceRegistry _registry;
    private readonly IngestReadiness? _readiness;

    public RegistrySubscriber(
        ILogger<RegistrySubscriber> logger, IConfiguration config, DeviceRegistry registry,
        IngestReadiness? readiness = null)
    {
        _logger = logger;
        _config = config;
        _registry = registry;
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
            .WithClientId($"vpp-ingest-registry-{Environment.ProcessId}")
            .WithCleanSession()
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        await MqttConnection.ConnectWithRetryAsync(
            client, options, host, port, LogConnected, LogBrokerNotReady, stoppingToken)
            .ConfigureAwait(false);

        MqttClientSubscribeResult subscription = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(Topics.Registry, MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            stoppingToken).ConfigureAwait(false);

        _readiness?.MarkSubscribed(Topics.Registry, client, subscription);
        LogSubscribed(Topics.Registry);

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
        ReadOnlySequence<byte> sequence = args.ApplicationMessage.Payload;
        ReadOnlySpan<byte> payload = sequence.IsSingleSegment
            ? sequence.FirstSpan
            : BuffersExtensions.ToArray(in sequence);

        if (!MessageSerializer.TryParse(Registry.Parser, payload, out Registry? registry) || registry is null)
        {
            LogMalformed(payload.Length);
            return Task.CompletedTask;
        }

        _registry.Load(registry);
        LogLoaded(registry.RunId, registry.Devices.Count, registry.Homes.Count);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Subscribed to {TopicFilter}")]
    private partial void LogSubscribed(string topicFilter);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Loaded registry for run {RunId}: {DeviceCount} devices, {HomeCount} homes")]
    private partial void LogLoaded(uint runId, int deviceCount, int homeCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Malformed registry payload ({ByteCount} bytes); dropped")]
    private partial void LogMalformed(int byteCount);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
