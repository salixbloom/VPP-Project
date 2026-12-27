using System.Collections.Concurrent;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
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

    [Fact]
    public async Task RegistrySubscriber_loads_a_published_registry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DeviceRegistry registry = new();
        using RegistrySubscriber subscriber = new(
            NullLogger<RegistrySubscriber>.Instance, _broker.Configuration(), registry);

        await subscriber.StartAsync(ct);
        try
        {
            using IMqttClient publisher = await _broker.ConnectClientAsync("registry-test-publisher", ct);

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

            await Eventually.PublishUntilAsync(
                () => publisher.PublishMessageAsync(Topics.Registry, published, ct),
                () => registry.Find(11) is not null);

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
        ConcurrentQueue<long> advances = new();
        clock.Advanced += advances.Enqueue;
        using ClockSubscriber subscriber = new(NullLogger<ClockSubscriber>.Instance, _broker.Configuration(), clock);

        await subscriber.StartAsync(ct);
        try
        {
            using IMqttClient publisher = await _broker.ConnectClientAsync("clock-test-publisher", ct);

            async Task PublishClock(long simTimeSeconds) => await publisher.PublishMessageAsync(
                Topics.Clock, new ClockState { SimTimeSeconds = simTimeSeconds, Mode = ClockMode.AsFastAsPossible }, ct);

            // Only the first publish can race the subscription: see PublishUntilAsync.
            await Eventually.PublishUntilAsync(
                () => PublishClock(100), () => clock.SimTimeSeconds == 100);

            // An older broadcast must not move the clock back. The broker keeps one publisher's messages
            // in order, so once 300 has arrived, 50 has been handled.
            await PublishClock(50);
            await PublishClock(300);
            await Eventually.UntilAsync(() => clock.SimTimeSeconds == 300);
            advances.ShouldBe([100L, 300L]);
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
}
