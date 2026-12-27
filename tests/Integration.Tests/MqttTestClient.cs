using Contracts;
using Google.Protobuf;
using MQTTnet;

namespace Integration.Tests;

/// <summary>Publishes contract messages the way the tests' stand-in devices and sims do.</summary>
internal static class MqttTestClient
{
    /// <summary>Serializes and publishes one message with the default QoS, not retained.</summary>
    public static async Task PublishMessageAsync<T>(
        this IMqttClient client, string topic, T message, CancellationToken ct)
        where T : IMessage
    {
        byte[] payload;
        using (PooledMessage pooled = MessageSerializer.Serialize(message))
        {
            payload = pooled.Span.ToArray();
        }

        await client.PublishAsync(
            new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).Build(), ct);
    }
}
