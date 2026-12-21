using Market.Sim.Storage;
using Npgsql;
using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// PLAN-phase2.md 3.6 against a real TimescaleDB: the ledger schema actually creates, and
/// <c>TimescaleSettlementLedger</c>'s upsert actually persists and de-duplicates - including
/// "restart mid-interval leaves no duplicate or missing entries," simulated the only way a test
/// can without actually killing a process: a fresh store instance against the same connection,
/// appending the identical entry a second time.
/// </summary>
[Trait("Category", "Integration")]
[Collection(TimescaleCollectionDefinition.Name)]
public sealed class SettlementLedgerStorageTests
{
    private readonly TimescaleContainer _db;

    public SettlementLedgerStorageTests(TimescaleContainer db) => _db = db;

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
    public async Task EnsureCreatedAsync_creates_the_ledger_table_and_is_idempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("ledger_schema_creation", ct);

        await LedgerSchema.EnsureCreatedAsync(dataSource, ct);
        await LedgerSchema.EnsureCreatedAsync(dataSource, ct); // idempotent: must not throw

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand exists = new(
            "SELECT count(*) FROM information_schema.tables "
            + "WHERE table_schema = 'ledger_schema_creation' AND table_name = 'settlement_ledger';",
            connection);
        long tableCount = (long)(await exists.ExecuteScalarAsync(ct))!;
        tableCount.ShouldBe(1L);
    }

    [Fact]
    public async Task Appending_the_same_entry_twice_writes_only_one_row()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("ledger_dedup", ct);
        await LedgerSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleSettlementLedger ledger = new(dataSource);

        LedgerEntry entry = new(7, LedgerServices.Capacity, 1800, 3600, 70.00m, 30.00m);

        await ledger.AppendAsync(entry, ct);
        await ledger.AppendAsync(entry, ct);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand count = new("SELECT count(*) FROM settlement_ledger;", connection);
        long rowCount = (long)(await count.ExecuteScalarAsync(ct))!;
        rowCount.ShouldBe(1L);
    }

    [Fact]
    public async Task Retrying_an_event_batch_keeps_the_revenue_and_penalty_once()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("ledger_event_batch", ct);
        await LedgerSchema.EnsureCreatedAsync(dataSource, ct);
        LedgerEntry[] batch =
        [
            new(7, LedgerServices.Capacity, 600, 600, 0.8m, 0.2m),
            new(7, LedgerServices.CapacityPenalty, 600, 600, -0.4m, -0.1m),
        ];
        TimescaleSettlementLedger ledger = new(dataSource);
        await ledger.AppendBatchAsync(batch, ct);
        await new TimescaleSettlementLedger(dataSource).AppendBatchAsync(batch, ct);
        IReadOnlyList<LedgerEntry> entries = await new TimescaleSettlementLedgerReader(dataSource).ReadAsync(600, 1200, ct);
        entries.Count.ShouldBe(2);
        entries.Sum(entry => entry.TotalUsd).ShouldBe(0.5m);
    }

    /// <summary>
    /// PLAN-phase2.md 3.6: "restart mid-interval leaves no duplicate or missing entries." A
    /// restart is a fresh process - a fresh <see cref="TimescaleSettlementLedger"/> instance
    /// against the same durable connection is the honest analogue, not a single long-lived
    /// instance that never stopped.
    /// </summary>
    [Fact]
    public async Task A_restart_mid_interval_leaves_no_duplicate_or_missing_entries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("ledger_restart", ct);
        await LedgerSchema.EnsureCreatedAsync(dataSource, ct);

        LedgerEntry entry = new(3, LedgerServices.Reserves, 7200, 3600, 35.00m, 15.00m);

        TimescaleSettlementLedger beforeRestart = new(dataSource);
        await beforeRestart.AppendAsync(entry, ct);

        // "Restart": a brand new instance, as a fresh process would construct, recomputing and
        // re-appending the same interval's entry.
        TimescaleSettlementLedger afterRestart = new(dataSource);
        await afterRestart.AppendAsync(entry, ct);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand select = new(
            "SELECT device_id, service, customer_share_usd, vpp_share_usd FROM settlement_ledger;",
            connection);
        await using NpgsqlDataReader reader = await select.ExecuteReaderAsync(ct);

        (await reader.ReadAsync(ct)).ShouldBeTrue("the entry must not be missing after the restart");
        reader.GetInt32(0).ShouldBe(3);
        reader.GetString(1).ShouldBe(LedgerServices.Reserves);
        reader.GetDecimal(2).ShouldBe(35.00m);
        reader.GetDecimal(3).ShouldBe(15.00m);
        (await reader.ReadAsync(ct)).ShouldBeFalse("the entry must not be duplicated after the restart");
    }

    [Fact]
    public async Task Different_services_for_the_same_device_and_interval_are_both_kept()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("ledger_distinct_services", ct);
        await LedgerSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleSettlementLedger ledger = new(dataSource);

        await ledger.AppendAsync(new LedgerEntry(1, LedgerServices.Capacity, 0, 3600, 10m, 5m), ct);
        await ledger.AppendAsync(new LedgerEntry(1, LedgerServices.Reserves, 0, 3600, 20m, 10m), ct);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct);
        await using NpgsqlCommand count = new("SELECT count(*) FROM settlement_ledger;", connection);
        long rowCount = (long)(await count.ExecuteScalarAsync(ct))!;
        rowCount.ShouldBe(2L);
    }
}
