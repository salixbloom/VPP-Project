using Market.Sim.Storage;
using Npgsql;
using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Integration.Tests;

/// <summary>PLAN-phase2.md 4's Money view against a real TimescaleDB: reads back exactly what was appended.</summary>
[Trait("Category", "Integration")]
[Collection(TimescaleCollectionDefinition.Name)]
public sealed class SettlementLedgerReaderTests
{
    private readonly TimescaleContainer _db;

    public SettlementLedgerReaderTests(TimescaleContainer db) => _db = db;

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
    public async Task Reads_back_only_entries_within_the_requested_window()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("ledger_reader_window", ct);
        await LedgerSchema.EnsureCreatedAsync(dataSource, ct);
        TimescaleSettlementLedger ledger = new(dataSource);

        await ledger.AppendAsync(new LedgerEntry(1, LedgerServices.Capacity, 100, 3600, 70m, 30m), ct);
        await ledger.AppendAsync(new LedgerEntry(2, LedgerServices.Reserves, 200, 3600, 14m, 6m), ct);
        await ledger.AppendAsync(new LedgerEntry(3, LedgerServices.DayAheadEnergy, 300, 3600, 7m, 3m), ct);

        TimescaleSettlementLedgerReader reader = new(dataSource);
        IReadOnlyList<LedgerEntry> entries = await reader.ReadAsync(150, 250, ct);

        entries.Count.ShouldBe(1);
        entries[0].DeviceId.ShouldBe(2u);
        entries[0].Service.ShouldBe(LedgerServices.Reserves);
        entries[0].TotalUsd.ShouldBe(20m);
    }

    [Fact]
    public async Task An_empty_ledger_returns_no_entries_rather_than_erroring()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using NpgsqlDataSource dataSource = await CreateIsolatedSchemaAsync("ledger_reader_empty", ct);
        await LedgerSchema.EnsureCreatedAsync(dataSource, ct);

        TimescaleSettlementLedgerReader reader = new(dataSource);
        IReadOnlyList<LedgerEntry> entries = await reader.ReadAsync(0, 1_000_000, ct);

        entries.ShouldBeEmpty();
    }
}
