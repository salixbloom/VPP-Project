using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using Shouldly;
using Vpp.Fleet;
using Vpp.Ingest;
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

    [Fact]
    public async Task A_published_constraint_transition_reaches_the_tracker_and_a_later_one_clears_it()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CircuitConstraintTracker constraints = new();
        using ConstraintSubscriber subscriber = new(
            NullLogger<ConstraintSubscriber>.Instance, _broker.Configuration(), constraints);

        await subscriber.StartAsync(ct);
        try
        {
            using IMqttClient publisher = await _broker.ConnectClientAsync("constraints-test-publisher", ct);

            async Task PublishConstraint(bool constrained) => await publisher.PublishMessageAsync(
                Topics.Constraints(7),
                new GridConstraint { CircuitId = 7, Constrained = constrained, LoadingFraction = 1.05f },
                ct);

            await Eventually.PublishUntilAsync(
                () => PublishConstraint(constrained: true), () => constraints.IsConstrained(7));

            await PublishConstraint(constrained: false);
            await Eventually.UntilAsync(() => !constraints.IsConstrained(7));
        }
        finally
        {
            await subscriber.StopAsync(CancellationToken.None);
        }
    }
}
