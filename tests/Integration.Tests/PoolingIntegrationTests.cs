using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;
using Shouldly;
using Vpp.Ingest;
using Vpp.Pooling;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// Decision 0057 against a real broker: a <c>GridConstraint</c> transition published on
/// <c>sim/{circuit}/constraints</c> actually reaches <see cref="ConstraintSubscriber"/> and is
/// reflected in <see cref="CircuitConstraintTracker"/>.
/// </summary>
[Trait("Category", "Integration")]
[Collection(MosquittoCollectionDefinition.Name)]
public sealed class PoolingIntegrationTests
{
    private readonly MosquittoContainer _broker;

    public PoolingIntegrationTests(MosquittoContainer broker) => _broker = broker;

    private IConfiguration BrokerConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection([
            new("MQTT_BROKER_HOST", _broker.Host),
            new("MQTT_BROKER_PORT", _broker.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ])
        .Build();

    [Fact]
    public async Task A_published_constraint_transition_reaches_the_tracker_and_a_later_one_clears_it()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CircuitConstraintTracker constraints = new();
        using ConstraintSubscriber subscriber = new(
            NullLogger<ConstraintSubscriber>.Instance, BrokerConfig(), constraints);

        await subscriber.StartAsync(ct);
        try
        {
            using IMqttClient publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithTcpServer(_broker.Host, _broker.Port)
                    .WithClientId("constraints-test-publisher")
                    .WithCleanSession()
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .Build(),
                ct);

            async Task PublishConstraint(bool constrained)
            {
                byte[] payload;
                using (PooledMessage pooled = MessageSerializer.Serialize(
                    new GridConstraint { CircuitId = 7, Constrained = constrained, LoadingFraction = 1.05f }))
                {
                    payload = pooled.Span.ToArray();
                }

                await publisher.PublishAsync(
                    new MqttApplicationMessageBuilder().WithTopic(Topics.Constraints(7)).WithPayload(payload).Build(),
                    ct);
            }

            // PublishUntilAsync, not a single publish then wait: BackgroundService.StartAsync
            // returns once ExecuteAsync is launched, not once its connect-and-subscribe
            // handshake has actually completed, and sim/{circuit}/constraints is not retained -
            // see the dated CONTINUITY.md entry on FleetStateIntegrationTests for the full story
            // behind why this test is written this way from the start rather than discovering
            // the same race again.
            await PublishUntilAsync(
                () => PublishConstraint(constrained: true), () => constraints.IsConstrained(7), TimeSpan.FromSeconds(30));

            await PublishConstraint(constrained: false);
            await WaitUntilAsync(() => !constraints.IsConstrained(7), TimeSpan.FromSeconds(30));
        }
        finally
        {
            await subscriber.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new(timeout);
        while (!condition())
        {
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Condition not met within {timeout}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        }
    }

    private static async Task PublishUntilAsync(Func<Task> publish, Func<bool> condition, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new(timeout);
        while (!condition())
        {
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Condition not met within {timeout}.");
            }

            await publish();
            await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None);
        }
    }
}
