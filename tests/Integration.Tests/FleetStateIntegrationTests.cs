using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;
using Npgsql;
using Shouldly;
using Tests.Shared;
using Vpp.Fleet;
using Vpp.Ingest;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// PLAN-phase2.md 2.2 (decision 0054) against real infrastructure: a real broker for the registry
/// and clock subscribers, and a real TimescaleDB for the restart rebuild.
/// </summary>
[Trait("Category", "Integration")]
[Collection(MosquittoCollectionDefinition.Name)]
public sealed class FleetStateIntegrationTests
{
    private readonly MosquittoContainer _broker;

    public FleetStateIntegrationTests(MosquittoContainer broker) => _broker = broker;

    private IConfiguration BrokerConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection([
            new("MQTT_BROKER_HOST", _broker.Host),
            new("MQTT_BROKER_PORT", _broker.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ])
        .Build();

    [Fact]
    public async Task RegistrySubscriber_loads_a_published_registry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DeviceRegistry registry = new();
        using RegistrySubscriber subscriber = new(
            NullLogger<RegistrySubscriber>.Instance, BrokerConfig(), registry);

        await subscriber.StartAsync(ct);
        try
        {
            using IMqttClient publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithTcpServer(_broker.Host, _broker.Port)
                    .WithClientId("registry-test-publisher")
                    .WithCleanSession()
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .Build(),
                ct);

            Registry published = new()
            {
                RunId = 3,
                Devices =
                {
                    new DeviceInfo
                    {
                        DeviceId = 11,
                        Kind = DeviceKind.Battery,
                        MaxChargeKw = 5f,
                        MaxDischargeKw = 5f,
                    },
                },
            };

            byte[] payload;
            using (PooledMessage pooled = MessageSerializer.Serialize(published))
            {
                payload = pooled.Span.ToArray();
            }

            // PublishUntilAsync, not a single publish then wait: BackgroundService.StartAsync
            // returns once ExecuteAsync has been launched, not once its connect-and-subscribe
            // handshake has actually completed. A publish sent before the subscription is live
            // is simply lost (this topic is not retained) - a race this test can lose on an
            // environment slow or fast enough to tip it, observed consistently failing in CI
            // (GitHub Actions) while passing locally. Retrying the publish until the condition
            // is observed removes the race without weakening what the test actually checks.
            await PublishUntilAsync(
                () => publisher.PublishAsync(
                    new MqttApplicationMessageBuilder().WithTopic(Topics.Registry).WithPayload(payload).Build(), ct),
                () => registry.Find(11) is not null,
                TimeSpan.FromSeconds(30));

            registry.RunId.ShouldBe(3u);
            registry.Find(11)!.Kind.ShouldBe(DeviceKind.Battery);
            registry.Find(11)!.MaxDischargeKw.ShouldBe(5f);
        }
        finally
        {
            await subscriber.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ClockSubscriber_tracks_the_latest_broadcast_sim_time()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ClockTracker clock = new();
        using ClockSubscriber subscriber = new(NullLogger<ClockSubscriber>.Instance, BrokerConfig(), clock);

        await subscriber.StartAsync(ct);
        try
        {
            using IMqttClient publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithTcpServer(_broker.Host, _broker.Port)
                    .WithClientId("clock-test-publisher")
                    .WithCleanSession()
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .Build(),
                ct);

            async Task PublishClock(long simTimeSeconds)
            {
                byte[] payload;
                using (PooledMessage pooled = MessageSerializer.Serialize(
                    new ClockState { SimTimeSeconds = simTimeSeconds, Mode = ClockMode.AsFastAsPossible }))
                {
                    payload = pooled.Span.ToArray();
                }

                await publisher.PublishAsync(
                    new MqttApplicationMessageBuilder().WithTopic(Topics.Clock).WithPayload(payload).Build(), ct);
            }

            // PublishUntilAsync for this first publish only: BackgroundService.StartAsync
            // returns once ExecuteAsync has been launched, not once its connect-and-subscribe
            // handshake has actually completed, so a publish sent immediately after StartAsync
            // can race ahead of the subscription (sim/clock is not a retained topic, so a lost
            // message never arrives). Later publishes in this test are safe as plain
            // publish-then-wait: by then the subscription is long since established.
            await PublishUntilAsync(
                () => PublishClock(100), () => clock.SimTimeSeconds == 100, TimeSpan.FromSeconds(30));

            // An out-of-order, older broadcast must not move reported progress backwards.
            await PublishClock(50);
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            clock.SimTimeSeconds.ShouldBe(100);

            await PublishClock(300);
            await WaitUntilAsync(() => clock.SimTimeSeconds == 300, TimeSpan.FromSeconds(30));
        }
        finally
        {
            await subscriber.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FleetStateRebuilder_seeds_the_latest_reading_per_device_from_a_real_database()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TimescaleFixture db = new();
        await db.StartAsync(ct);
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(db.ConnectionString);
        await Vpp.Ingest.Storage.TimescaleSchema.EnsureCreatedAsync(dataSource, ct);

        var store = new Vpp.Ingest.Storage.TimescaleTelemetryStore(dataSource);
        await store.WriteAsync(
            [
                new Vpp.Ingest.Storage.DeviceReadingRow(1, 1, 100, 2f, 0.2f, 20f, false, false),
                new Vpp.Ingest.Storage.DeviceReadingRow(1, 1, 200, 3f, 0.3f, 21f, false, false), // newer: should win
                new Vpp.Ingest.Storage.DeviceReadingRow(2, 1, 50, 9f, 0.9f, 22f, false, false),
            ],
            ct);

        FleetState fleetState = new(new DeviceRegistry());
        await FleetStateRebuilder.RebuildAsync(dataSource, fleetState, ct);

        DeviceSnapshot device1 = fleetState.Snapshot(1, nowSimTimeSeconds: 200)!;
        device1.LastSimTimeSeconds.ShouldBe(200);
        device1.LastPowerKw.ShouldBe(3f);
        device1.LastStateOfChargeFraction.ShouldBe(0.3f);
        device1.Confidence.ShouldBe(1f);

        DeviceSnapshot device2 = fleetState.Snapshot(2, nowSimTimeSeconds: 50)!;
        device2.LastPowerKw.ShouldBe(9f);

        fleetState.Snapshot(3, 0).ShouldBeNull("no row was ever written for device 3");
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

    /// <summary>
    /// Republishes until <paramref name="condition"/> is observed or <paramref name="timeout"/>
    /// elapses. For a publish that can race a subscriber's still-in-flight subscribe handshake
    /// (see call sites): a single lost, non-retained message would otherwise fail the test even
    /// though the subscriber is perfectly correct and the message would have arrived on any
    /// later broadcast.
    /// </summary>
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
