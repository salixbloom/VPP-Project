using Contracts;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace Sim.Host;

/// <summary>The simulator's connection to one broker. It does not reconnect by itself after a drop.</summary>
internal sealed partial class BrokerConnection : IDisposable
{
    private const int MaxConnectAttempts = 30;

    private readonly ILogger _logger;
    private readonly string _host;
    private readonly int _port;
    private readonly MqttClientOptions _options;

    internal BrokerConnection(string host, int port, ILogger logger)
    {
        _logger = logger;
        _host = host;
        _port = port;
        Client = new MqttClientFactory().CreateMqttClient();
        _options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"sim-host-{Environment.ProcessId}")
            .WithCleanSession()
            // MQTT 5 is required, not merely preferred: user properties carry the W3C trace
            // context, and 3.1.1 has no equivalent. Falling back would silently break the
            // publish-to-receive trace that PLAN.md 0.6 asserts.
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();
    }

    internal IMqttClient Client { get; }

    public void Dispose() => Client.Dispose();

    /// <summary>
    /// The broker container may not accept connections when this service starts: Aspire starts
    /// resources concurrently, so retrying is the normal path rather than an error case.
    /// </summary>
    internal async Task ConnectWithRetryAsync(CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await Client.ConnectAsync(_options, ct).ConfigureAwait(false);
                LogConnected(_host, _port);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= MaxConnectAttempts)
                {
                    throw;
                }

                LogBrokerNotReady(_host, _port, attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
    }

    internal Task PublishAsync(MqttApplicationMessage message, CancellationToken cancellationToken) =>
        PublishAsync(Client, message, cancellationToken);

    /// <summary>Publishes and waits for the acknowledgement. A refusal from the broker is an error.</summary>
    internal static async Task PublishAsync(
        IMqttClient client, MqttApplicationMessage message, CancellationToken cancellationToken)
    {
        MqttClientPublishResult result = await client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new IOException($"Broker rejected {message.Topic} with {result.ReasonCode}.");
        }
    }

    /// <summary>Starts an at-least-once message that owns a copy of the serialized payload.</summary>
    internal static MqttApplicationMessageBuilder CreateMessage(string topic, IMessage message) =>
        new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(Serialize(message))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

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

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
