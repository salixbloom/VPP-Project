using System.Globalization;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Sim.Host;
using Vpp.Fleet;
using Vpp.Ingest;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// Decision 0072: <c>Sim.Host</c>'s stub telemetry loop now registers its two fake devices once,
/// before any telemetry, so <c>Vpp.Fleet.DeviceRegistry</c> is no longer permanently empty against
/// the stub - which is what made pooling, eligibility, and the dashboard's Fleet/Pools table and
/// map show nothing no matter how long the stub ran. This is the real publish-to-subscribe path
/// (<see cref="TelemetryPublisher"/> publishing, <see cref="RegistrySubscriber"/> receiving),
/// against a real broker - <c>RegistrySubscriber</c>'s own existing test in
/// <c>FleetStateIntegrationTests.cs</c> only proves the subscriber side, against a message it
/// builds and publishes by hand.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StubRegistryIntegrationTests : IClassFixture<MosquittoContainer>
{
    private readonly MosquittoContainer _broker;

    public StubRegistryIntegrationTests(MosquittoContainer broker) => _broker = broker;

    private IConfiguration StubConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection([
            new("MQTT_BROKER_HOST", _broker.Host),
            new("MQTT_BROKER_PORT", _broker.Port.ToString(CultureInfo.InvariantCulture)),
        ])
        .Build();

    [Fact]
    public async Task Stub_telemetry_loop_registers_its_two_fake_devices_before_any_telemetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        SimControlState control = new();
        PublishLag lag = new(TimeProvider.System);
        PublishLog log = new();
        using SimulationMetrics metrics = new(lag);
        using TelemetryPublisher publisher = new(
            NullLogger<TelemetryPublisher>.Instance, StubConfig(), log, lag, metrics,
            new NoOpLifetime(), control);

        DeviceRegistry registry = new();
        using RegistrySubscriber subscriber = new(
            NullLogger<RegistrySubscriber>.Instance, StubConfig(), registry);

        // Subscriber started AFTER the publisher: proves the registry is retained, not just sent
        // once to whoever happens to already be connected. Aspire does not order Vpp.Ingest's own
        // connection ahead of Sim.Host's publish, so a late subscriber is the normal case, not an
        // edge case.
        await publisher.StartAsync(ct);
        try
        {
            // StartAsync does not wait for the background MQTT connection. Observe a telemetry
            // publish first, so the later subscriber can only obtain the retained registry.
            await WaitUntilAsync(() => log.Snapshot().Batches > 0, TimeSpan.FromSeconds(10), ct);
            await subscriber.StartAsync(ct);
            try
            {
                await WaitUntilAsync(() => registry.Find(1) is not null, TimeSpan.FromSeconds(10), ct);

                DeviceInfo? battery = registry.Find(1);
                battery.ShouldNotBeNull();
                registry.RunId.ShouldBe(1u);
                battery.Kind.ShouldBe(DeviceKind.Battery);
                battery.Enrolled.ShouldBeTrue();
                battery.MaxDischargeKw.ShouldBeGreaterThanOrEqualTo(5.0f, "must clear RtoBaaja2108's MinimumFacilityKw");
                registry.CircuitFor(1).ShouldBe(1u);

                DeviceInfo? solar = registry.Find(2);
                solar.ShouldNotBeNull();
                solar.Kind.ShouldBe(DeviceKind.SolarPv, "device 2's reading already represents export (decision 0001); the registry should say so honestly");
            }
            finally
            {
                await subscriber.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Configured_city_publishes_its_actual_registry_for_a_late_subscriber()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string scenarioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(scenarioPath, """
                {
                  "runId": 73, "startUtc": "2024-01-01T00:00:00Z",
                  "durationSeconds": 1, "speed": 0,
                  "syntheticCity": {
                    "homeCount": 4, "substationCount": 2, "circuitCount": 2,
                    "transformersPerCircuit": 1, "homesPerTransformer": 2,
                    "adoption": { "battery": 1, "solarPv": 1, "enrollment": 1 }
                  }
                }
                """, ct);
            IConfiguration config = StubConfig();
            config["SIM_SCENARIO_PATH"] = scenarioPath;
            PublishLag lag = new(TimeProvider.System);
            PublishLog log = new();
            using SimulationMetrics metrics = new(lag);
            using TelemetryPublisher publisher = new(NullLogger<TelemetryPublisher>.Instance,
                config, log, lag, metrics, new NoOpLifetime(), new SimControlState());
            DeviceRegistry registry = new();
            using RegistrySubscriber subscriber = new(NullLogger<RegistrySubscriber>.Instance, config, registry);
            await publisher.StartAsync(ct);
            try
            {
                await WaitUntilAsync(() => log.Snapshot().Batches == 2, TimeSpan.FromSeconds(10), ct);
                await subscriber.StartAsync(ct);
                try
                {
                    await WaitUntilAsync(() => registry.RunId == 73, TimeSpan.FromSeconds(10), ct);
                    RegistrySnapshot snapshot = registry.Snapshot();
                    snapshot.Homes.Count.ShouldBe(4);
                    snapshot.Homes.Values.Select(home => home.CircuitId).Distinct().Order().ShouldBe([1u, 2u]);
                    DeviceInfo[] batteries = snapshot.Devices.Values.Where(device => device.Kind == DeviceKind.Battery).ToArray();
                    batteries.Length.ShouldBe(4);
                    batteries.ShouldAllBe(device => device.Enrolled && device.ReserveFloorFraction == 0.2f);
                    snapshot.Devices.Values.ShouldAllBe(device => snapshot.Homes.ContainsKey(device.HomeId));
                }
                finally
                {
                    await subscriber.StopAsync(CancellationToken.None);
                }
            }
            finally
            {
                await publisher.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            File.Delete(scenarioPath);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
        }
    }

    private sealed class NoOpLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
