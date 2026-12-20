using Npgsql;

namespace Market.Sim.Storage;

/// <summary>
/// Creates the settlement ledger table, idempotently - mirrors
/// <c>Vpp.Ingest.Storage.TimescaleSchema</c>'s own shape for the same reason: one schema, one
/// version, nothing to migrate between yet.
/// </summary>
internal static class LedgerSchema
{
    private const string CreateSettlementLedger = """
        CREATE TABLE IF NOT EXISTS settlement_ledger (
            device_id INTEGER NOT NULL,
            service TEXT NOT NULL,
            interval_start_seconds BIGINT NOT NULL,
            interval_duration_seconds INTEGER NOT NULL,
            customer_share_usd NUMERIC NOT NULL,
            vpp_share_usd NUMERIC NOT NULL,
            UNIQUE (device_id, service, interval_start_seconds)
        );
        """;

    public static async Task EnsureCreatedAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
#pragma warning disable CA2100 // CreateSettlementLedger is this file's own constant, never external input.
            NpgsqlCommand command = new(CreateSettlementLedger, connection);
#pragma warning restore CA2100
            try
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await command.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
