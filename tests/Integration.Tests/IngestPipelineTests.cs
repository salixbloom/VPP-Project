using System.Diagnostics.Metrics;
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
using Vpp.Ingest;
using Vpp.Ingest.Pipeline;
using Vpp.Ingest.Storage;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// The real pipeline end to end: a real Mosquitto broker, real subscribers
/// (<see cref="TelemetrySubscriber"/>, <see cref="MeterSubscriber"/>), real channels, real
/// batch-draining writer services, and a real TimescaleDB - assembled the same way
/// <c>Vpp.Ingest</c>'s <c>Program.cs</c> assembles them, rather than through DI. Everything else
/// in this decision (0053) is proven against fakes or the store layer alone; this is the one test
/// that proves the wiring between them actually works.
/// </summary>
[Trait("Category", "Integration")]
[Collection(MosquittoCollectionDefinition.Name)]
public sealed class IngestPipelineTests
{
    private readonly MosquittoContainer _broker;

    public IngestPipelineTests(MosquittoContainer broker) => _broker = broker;

    [Fact]
    public async Task A_published_telemetry_and_meter_batch_are_persisted_through_the_real_pipeline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A fresh container per test (unlike the shared broker): schema isolation the way
        // IngestStorageTests does it would work here too, but a dedicated container is simpler
        // and this test does not run often enough for the extra seconds to matter.
        await using TimescaleFixture db = new();
        await db.StartAsync(ct);
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(db.ConnectionString);
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);

        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection([
                new("MQTT_BROKER_HOST", _broker.Host),
                new("MQTT_BROKER_PORT", _broker.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ])
            .Build();

        using Meter meter = new("ingest-pipeline-test");
        IngestChannel<DeviceReadingRow> telemetryChannel = new(meter, "test-telemetry");
        IngestChannel<MeterIntervalRow> meterChannel = new(meter, "test-meters");
        TimescaleTelemetryStore telemetryStore = new(dataSource);
        TimescaleMeterStore meterStore = new(dataSource);

        IngestReadiness readiness = new();
        Vpp.Fleet.DeviceRegistry registry = new();
        registry.Load(new Registry { RunId = 1, Devices = { new DeviceInfo { DeviceId = 55, HomeId = 55, Kind = DeviceKind.BaseLoad } } });
        Vpp.Fleet.FleetState fleet = new(registry);
        using TelemetrySubscriber telemetrySubscriber = new(
            NullLogger<TelemetrySubscriber>.Instance, config, new IngestState(), telemetryChannel,
            fleet, readiness, selector: new ReadingSelector(ReadingStorage.Changes, registry, new Vpp.Fleet.CircuitConstraintTracker()));
        using MeterSubscriber meterSubscriber = new(
            NullLogger<MeterSubscriber>.Instance, config, meterChannel, readiness: readiness);
        using TelemetryWriterService telemetryWriter = new(telemetryChannel, telemetryStore);
        using MeterWriterService meterWriter = new(meterChannel, meterStore);

        IHostedService[] services =
            [telemetrySubscriber, meterSubscriber, telemetryWriter, meterWriter];

        foreach (IHostedService service in services)
        {
            await service.StartAsync(ct);
        }

        try
        {
            // StartAsync returns before the subscriptions exist, and a message published before
            // then is not retained: it would be lost and the test would wait for it in vain.
            await WaitUntilAsync(() => Task.FromResult(readiness.SubscriptionCount == 2), TimeSpan.FromSeconds(20));

            using IMqttClient publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithTcpServer(_broker.Host, _broker.Port)
                    .WithClientId("ingest-pipeline-test-publisher")
                    .WithCleanSession()
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .Build(),
                ct);

            TelemetryBatch telemetryBatch = new()
            {
                CircuitId = 9,
                Sequence = 1,
                SimTimeSeconds = 120,
                Readings =
                {
                    new DeviceReading
                    {
                        DeviceId = 55,
                        SimTimeSeconds = 120,
                        PowerKw = 4.25f,
                        StateOfChargeFraction = 0.4f,
                        TemperatureC = 19f,
                    },

                    // A wobble: the live fleet must see it, and the database must not keep it (0088).
                    new DeviceReading { DeviceId = 55, SimTimeSeconds = 121, PowerKw = 4.5f },
                },
            };

            MeterBatch meterBatch = new()
            {
                CircuitId = 9,
                Sequence = 1,
                SimTimeSeconds = 300,
                Intervals =
                {
                    new MeterInterval
                    {
                        HomeId = 55,
                        IntervalStartSeconds = 0,
                        IntervalDurationSeconds = 300,
                        ImportKwh = 2.5,
                        ExportKwh = 0.1,
                    },
                },
            };

            byte[] telemetryBytes;
            using (PooledMessage telemetryPayload = MessageSerializer.Serialize(telemetryBatch))
            {
                telemetryBytes = telemetryPayload.Span.ToArray();
            }

            byte[] meterBytes;
            using (PooledMessage meterPayload = MessageSerializer.Serialize(meterBatch))
            {
                meterBytes = meterPayload.Span.ToArray();
            }

            await publisher.PublishAsync(
                new MqttApplicationMessageBuilder()
                    .WithTopic(Topics.Telemetry(9))
                    .WithPayload(telemetryBytes)
                    .Build(),
                ct);

            await publisher.PublishAsync(
                new MqttApplicationMessageBuilder()
                    .WithTopic(Topics.Meters(9))
                    .WithPayload(meterBytes)
                    .Build(),
                ct);

            await WaitUntilAsync(
                () => Task.FromResult(fleet.Snapshot(55, 121) is { LastPowerKw: 4.5f }), TimeSpan.FromSeconds(20));

            await WaitUntilAsync(
                async () =>
                {
                    await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
                    await using NpgsqlCommand count = new("SELECT count(*) FROM device_readings;", connection);
                    return (long)(await count.ExecuteScalarAsync(ct))! == 1L;
                },
                TimeSpan.FromSeconds(20));

            await WaitUntilAsync(
                async () =>
                {
                    await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
                    await using NpgsqlCommand count = new("SELECT count(*) FROM meter_intervals;", connection);
                    return (long)(await count.ExecuteScalarAsync(ct))! == 1L;
                },
                TimeSpan.FromSeconds(20));

            await using (NpgsqlConnection verifyReadings = await dataSource.OpenConnectionAsync(ct))
            {
                await using NpgsqlCommand readingSelect = new(
                    "SELECT device_id, circuit_id, power_kw FROM device_readings;", verifyReadings);
                await using NpgsqlDataReader readingReader = await readingSelect.ExecuteReaderAsync(ct);
                (await readingReader.ReadAsync(ct)).ShouldBeTrue();
                readingReader.GetInt32(0).ShouldBe(55);
                readingReader.GetInt32(1).ShouldBe(9);
                readingReader.GetFloat(2).ShouldBe(4.25f);
            }

            await using (NpgsqlConnection verifyIntervals = await dataSource.OpenConnectionAsync(ct))
            {
                await using NpgsqlCommand intervalSelect = new(
                    "SELECT home_id, circuit_id, import_kwh FROM meter_intervals;", verifyIntervals);
                await using NpgsqlDataReader intervalReader = await intervalSelect.ExecuteReaderAsync(ct);
                (await intervalReader.ReadAsync(ct)).ShouldBeTrue();
                intervalReader.GetInt32(0).ShouldBe(55);
                intervalReader.GetInt32(1).ShouldBe(9);
                intervalReader.GetDouble(2).ShouldBe(2.5);
            }
        }
        finally
        {
            foreach (IHostedService service in services)
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new(timeout);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Condition not met within {timeout}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        }
    }
}
