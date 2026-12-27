using System.Collections.Concurrent;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MQTTnet;

namespace Vpp.Ingest;

/// <summary>Readiness includes all six MQTT receive subscriptions, not merely HTTP startup.</summary>
internal sealed class IngestReadiness : IHealthCheck
{
    private const int RequiredSubscriptions = 6;
    private readonly ConcurrentDictionary<string, IMqttClient> _subscribers = new(StringComparer.Ordinal);

    internal int SubscriptionCount => _subscribers.Count;

    internal void MarkSubscribed(string topic, IMqttClient client, MqttClientSubscribeResult result)
    {
        if (result.Items.Count != 1 || result.Items.Single().ResultCode is not
            (MqttClientSubscribeResultCode.GrantedQoS1 or MqttClientSubscribeResultCode.GrantedQoS2))
        {
            throw new InvalidOperationException($"Broker refused ingest subscription {topic}.");
        }

        _subscribers[topic] = client;
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        bool ready = _subscribers.Count == RequiredSubscriptions && _subscribers.Values.All(client => client.IsConnected);
        return Task.FromResult(ready ? HealthCheckResult.Healthy() :
            HealthCheckResult.Unhealthy("Waiting for MQTT ingest subscriptions."));
    }
}
