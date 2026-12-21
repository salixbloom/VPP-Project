using Npgsql;
using Shouldly;
using Vpp.Ingest.Storage;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// PLAN-phase2.md 4's replay view against a real TimescaleDB: <see cref="TimescaleTelemetryHistoryReader"/>
/// reads back exactly what was written, over the requested sim-time window.
/// </summary>
[Trait("Category", "Integration")]
[Collection(TimescaleCollectionDefinition.Name)]
public sealed class TelemetryHistoryReaderTests
{
    private readonly TimescaleContainer _db;

    public TelemetryHistoryReaderTests(TimescaleContainer db) => _db = db;

    private async Task<NpgsqlDataSource> CreateIsolatedSchemaAsync(string schemaName, CancellationToken ct)
    {
        NpgsqlDataSourceBuilder builder = new(_db.ConnectionString)
        {
            ConnectionStringBuilder = { SearchPath = $"{schemaName},public" },
        };
        NpgsqlDataSource dataSource = builder.Build();

        await using NpgsqlConnection admin = new(_db.ConnectionString);
        await admin.OpenAsync(ct);

#pragma warning disable CA2100 // schemaName is always a fixed literal below, never external input.
        await using (NpgsqlCommand create = new($"CREATE SCHEMA IF NOT EXISTS \"{schemaName}\";", admin))
#pragma warning restore CA2100
        {
            await create.ExecuteNonQueryAsync(ct);
        }

        return dataSource;
    }

    [Fact]
    public async Task Reads_back_only_the_readings_within_the_requested_window()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("history_reader_window", ct);
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleTelemetryStore store = new(dataSource);

        DeviceReadingRow before = new(1, 1, 100, 1f, 0.5f, 20f, false, false);
        DeviceReadingRow within = new(1, 1, 200, 2f, 0.6f, 20f, false, false);
        DeviceReadingRow after = new(1, 1, 300, 3f, 0.7f, 20f, false, false);
        await store.WriteAsync([before, within, after], ct);

        TimescaleTelemetryHistoryReader reader = new(dataSource);
        (await reader.ReadRangeAsync(ct)).ShouldBe(new HistoryRange(100, 300));
        IReadOnlyList<DeviceReadingRow> rows = await reader.ReadAsync(150, 250, ct);

        rows.Count.ShouldBe(1);
        rows[0].SimTimeSeconds.ShouldBe(200L);
        rows[0].PowerKw.ShouldBe(2f);
    }

    [Fact]
    public async Task Returns_rows_ordered_by_sim_time_regardless_of_write_order()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("history_reader_order", ct);
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleTelemetryStore store = new(dataSource);

        await store.WriteAsync(
        [
            new DeviceReadingRow(1, 1, 300, 3f, 0, 0, false, false),
            new DeviceReadingRow(2, 1, 100, 1f, 0, 0, false, false),
            new DeviceReadingRow(1, 1, 200, 2f, 0, 0, false, false),
        ],
            ct);

        TimescaleTelemetryHistoryReader reader = new(dataSource);
        IReadOnlyList<DeviceReadingRow> rows = await reader.ReadAsync(0, 1000, ct);

        rows.Select(row => row.SimTimeSeconds).ShouldBe([100L, 200L, 300L]);
    }

    [Fact]
    public async Task An_empty_window_returns_no_rows_rather_than_erroring()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("history_reader_empty", ct);
        await TimescaleSchema.EnsureCreatedAsync(dataSource, ct);

        TimescaleTelemetryHistoryReader reader = new(dataSource);
        (await reader.ReadRangeAsync(ct)).ShouldBeNull();
        IReadOnlyList<DeviceReadingRow> rows = await reader.ReadAsync(0, 100, ct);

        rows.ShouldBeEmpty();
    }
}
