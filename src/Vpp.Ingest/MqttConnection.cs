using System.Buffers;
using Microsoft.Extensions.Configuration;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using OpenTelemetry.Context.Propagation;
using ServiceDefaults;

namespace Vpp.Ingest;

/// <summary>
/// The MQTT connection handling this project's subscribers and publishers share: broker address,
/// client options, connect-with-retry, the subscription lifecycle and reading a received message.
/// </summary>
internal static class MqttConnection
{
    private const int MaxConnectAttempts = 30;

    /// <summary>The configured broker, or the local default.</summary>
    public static (string Host, int Port) BrokerAddress(IConfiguration config) =>
        (config["MQTT_BROKER_HOST"] ?? "localhost",
            int.TryParse(config["MQTT_BROKER_PORT"], out int port) ? port : 1883);

    public static MqttClientOptions Options(string host, int port, string clientId) =>
        new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId(clientId)
            .WithCleanSession()
            // Must match the publisher: user properties carrying the trace context are an MQTT 5
            // feature.
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

    /// <summary>Connects, subscribes to one topic filter and delivers its messages until
    /// <paramref name="stoppingToken"/> is cancelled, then disconnects.</summary>
    /// <param name="onConnected">Called with the host and port after a successful connect, for logging.</param>
    /// <param name="onRetry">Called with the host, port, attempt number and failure reason before
    /// each retry, for logging.</param>
    /// <param name="onSubscribed">Called with the topic filter once subscribed, for logging.</param>
    /// <param name="onDisconnected">Called whenever the client reports a disconnect.</param>
    public static async Task RunSubscriptionAsync(
        IConfiguration config,
        string clientId,
        string topicFilter,
        Func<MqttApplicationMessageReceivedEventArgs, Task> onMessage,
        IngestReadiness? readiness,
        Action<string, int> onConnected,
        Action<string, int, int, string> onRetry,
        Action<string> onSubscribed,
        CancellationToken stoppingToken,
        Action? onDisconnected = null)
    {
        (string host, int port) = BrokerAddress(config);

        using IMqttClient client = new MqttClientFactory().CreateMqttClient();

        client.ApplicationMessageReceivedAsync += onMessage;
        if (onDisconnected is not null)
        {
            client.DisconnectedAsync += _ =>
            {
                onDisconnected();
                return Task.CompletedTask;
            };
        }

        await ConnectWithRetryAsync(
            client, Options(host, port, clientId), host, port, onConnected, onRetry, stoppingToken)
            .ConfigureAwait(false);

        MqttClientSubscribeResult subscription = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(topicFilter, MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            stoppingToken).ConfigureAwait(false);

        readiness?.MarkSubscribed(topicFilter, client, subscription);
        onSubscribed(topicFilter);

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

    /// <summary>The message's payload, copied only when it is split across segments.</summary>
    public static ReadOnlySpan<byte> PayloadOf(MqttApplicationMessage message)
    {
        ReadOnlySequence<byte> sequence = message.Payload;
        return sequence.IsSingleSegment
            ? sequence.FirstSpan
            : BuffersExtensions.ToArray(in sequence);
    }

    /// <summary>
    /// Reads the W3C trace context out of the message's user properties. Returns a default context
    /// when there are none, which makes the receive a root activity - the degradation path for a
    /// publisher that is not instrumented, or an MQTT 3.1.1 broker path where user properties do
    /// not survive.
    /// </summary>
    public static PropagationContext ExtractParent(MqttApplicationMessage message)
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

    /// <summary>Connects, retrying on failure up to <see cref="MaxConnectAttempts"/> times with a
    /// 1-second delay between attempts.</summary>
    /// <param name="onConnected">Called with the host and port after a successful connect, for logging.</param>
    /// <param name="onRetry">Called with the host, port, attempt number and failure reason before
    /// each retry, for logging.</param>
    public static async Task ConnectWithRetryAsync(
        IMqttClient client,
        MqttClientOptions options,
        string host,
        int port,
        Action<string, int> onConnected,
        Action<string, int, int, string> onRetry,
        CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await client.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
                onConnected(host, port);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= MaxConnectAttempts)
                {
                    throw;
                }

                onRetry(host, port, attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
