using Npgsql;
using Shouldly;
using Vpp.Ingest.Storage;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// Decision 0053 against a real TimescaleDB: the schema actually creates (including the
/// integer-column <c>by_range</c> hypertables, which this decision's research could not fully
/// confirm from docs alone - see the decision record), and the stores' <c>unnest</c>-based
/// upsert actually persists and de-duplicates.
/// </summary>
[Trait("Category", "Integration")]
[Collection(TimescaleCollectionDefinition.Name)]
public sealed class IngestStorageTests
{
    private readonly TimescaleContainer _db;

    public IngestStorageTests(TimescaleContainer db) => _db = db;

    /// <summary>
    /// Each test gets its own schema so the shared container (one per collection - starting a
    /// database costs seconds) does not leak rows or re-run <c>CREATE TABLE</c> between tests.
    /// </summary>
    private async Task<NpgsqlDataSource> CreateIsolatedSchemaAsync(string schemaName, CancellationToken ct)
    {
        // "public" must stay on the path alongside the test's own schema: TimescaleDB's own
        // functions (create_hypertable, by_range) live there, and a search_path that omits it
        // makes Postgres unable to resolve them at all ("function by_range(...) does not exist"
        // - found by running this against a real container and getting exactly that error before
        // this fix, not by reasoning about it).
        NpgsqlDataSourceBuilder builder = new(_db.ConnectionString)
        {
            ConnectionStringBuilder = { SearchPath = $"{schemaName},public" },
        };
        NpgsqlDataSource dataSource = builder.Build();

        await using NpgsqlConnection admin = new(_db.ConnectionString);
        await admin.OpenAsync(ct);

        // schemaName is always a fixed literal passed by a test method in this file below, never
        // external input.
#pragma warning disable CA2100
        await using (NpgsqlCommand create = new($"CREATE SCHEMA IF NOT EXISTS \"{schemaName}\";", admin))
#pragma warning restore CA2100
        {
            await create.ExecuteNonQueryAsync(ct);
        }

        return dataSource;
    }

    [Fact]
    public async Task EnsureCreatedAsync_creates_both_hypertables_and_is_idempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource =
            await CreateIsolatedSchemaAsync("schema_creation", ct);

        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);

        // Idempotent: a second call against the same schema must not throw (if_not_exists).
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand hypertables = new(
            "SELECT hypertable_name FROM timescaledb_information.hypertables "
            + "WHERE hypertable_schema = 'schema_creation' ORDER BY hypertable_name;",
            connection);
        await using NpgsqlDataReader reader = await hypertables.ExecuteReaderAsync(ct);

        List<string> names = [];
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(0));
        }

        names.ShouldBe(["device_readings", "meter_intervals"]);
    }

    [Fact]
    public async Task TimescaleTelemetryStore_writes_rows_and_deduplicates_by_device_and_sim_time()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource =
            await CreateIsolatedSchemaAsync("telemetry_store_writes", ct);
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleTelemetryStore store = new(dataSource);

        DeviceReadingRow row = new(
            DeviceId: 7, CircuitId: 3, SimTimeSeconds: 1800,
            PowerKw: 3.5f, StateOfChargeFraction: 0.6f, TemperatureC: 21.5f,
            IsHeartbeat: true, UnderDispatch: false);

        await store.WriteAsync([row], ct);

        // Decision 0048: a retried batch resends with its original sequence - and therefore the
        // same readings - so a second write of the identical row must be a no-op, not a duplicate
        // or a failure.
        await store.WriteAsync([row], ct);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand count = new("SELECT count(*) FROM device_readings;", connection);
        long rowCount = (long)(await count.ExecuteScalarAsync(ct))!;
        rowCount.ShouldBe(1L);

        await using NpgsqlCommand select = new(
            "SELECT device_id, circuit_id, power_kw, state_of_charge_fraction, temperature_c, "
            + "is_heartbeat, under_dispatch FROM device_readings;",
            connection);
        await using NpgsqlDataReader reader = await select.ExecuteReaderAsync(ct);
        (await reader.ReadAsync(ct)).ShouldBeTrue();
        reader.GetInt32(0).ShouldBe(7);
        reader.GetInt32(1).ShouldBe(3);
        reader.GetFloat(2).ShouldBe(3.5f);
        reader.GetFloat(3).ShouldBe(0.6f);
        reader.GetFloat(4).ShouldBe(21.5f);
        reader.GetBoolean(5).ShouldBeTrue();
        reader.GetBoolean(6).ShouldBeFalse();
    }

    [Fact]
    public async Task TimescaleMeterStore_writes_rows_and_deduplicates_by_home_and_interval_start()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource =
            await CreateIsolatedSchemaAsync("meter_store_writes", ct);
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleMeterStore store = new(dataSource);

        MeterIntervalRow row = new(
            HomeId: 12, CircuitId: 2, IntervalStartSeconds: 3600,
            IntervalDurationSeconds: 300, ImportKwh: 1.25, ExportKwh: 0.0);

        await store.WriteAsync([row], ct);
        await store.WriteAsync([row], ct); // retried delivery: must not duplicate

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand count = new("SELECT count(*) FROM meter_intervals;", connection);
        long rowCount = (long)(await count.ExecuteScalarAsync(ct))!;
        rowCount.ShouldBe(1L);

        await using NpgsqlCommand select = new(
            "SELECT home_id, circuit_id, interval_duration_seconds, import_kwh, export_kwh "
            + "FROM meter_intervals;",
            connection);
        await using NpgsqlDataReader reader = await select.ExecuteReaderAsync(ct);
        (await reader.ReadAsync(ct)).ShouldBeTrue();
        reader.GetInt32(0).ShouldBe(12);
        reader.GetInt32(1).ShouldBe(2);
        reader.GetInt32(2).ShouldBe(300);
        reader.GetDouble(3).ShouldBe(1.25);
        reader.GetDouble(4).ShouldBe(0.0);
    }

    [Fact]
    public async Task Overlapping_batches_written_at_once_neither_deadlock_nor_duplicate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource =
            await CreateIsolatedSchemaAsync("telemetry_store_overlap", ct);
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleTelemetryStore store = new(dataSource);

        // The same new readings in opposite orders: without a common order, each write waits for
        // rows the other has just added.
        for (int second = 0; second < 10; second++)
        {
            DeviceReadingRow[] rows = Enumerable.Range(0, 5000)
                .Select(i => new DeviceReadingRow((uint)i, 1, second, i, 0, 0, false, false))
                .ToArray();
            DeviceReadingRow[] reversed = rows.Reverse().ToArray();
            await Task.WhenAll(store.WriteAsync(rows, ct), store.WriteAsync(reversed, ct),
                store.WriteAsync(rows, ct), store.WriteAsync(reversed, ct));
        }

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand count = new("SELECT count(*) FROM device_readings;", connection);
        ((long)(await count.ExecuteScalarAsync(ct))!).ShouldBe(50_000L);
    }

    [Fact]
    public async Task TimescaleTelemetryStore_writes_a_full_batch_in_one_call()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource =
            await CreateIsolatedSchemaAsync("telemetry_store_batch", ct);
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleTelemetryStore store = new(dataSource);

        DeviceReadingRow[] rows = Enumerable.Range(0, 250)
            .Select(i => new DeviceReadingRow(
                (uint)i, CircuitId: 1, SimTimeSeconds: i, PowerKw: i, 0, 0, false, false))
            .ToArray();

        await store.WriteAsync(rows, ct);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand count = new("SELECT count(*) FROM device_readings;", connection);
        long rowCount = (long)(await count.ExecuteScalarAsync(ct))!;
        rowCount.ShouldBe(250L);
    }
}
