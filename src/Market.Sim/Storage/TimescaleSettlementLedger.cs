using Npgsql;
using Vpp.Settlement;

namespace Market.Sim.Storage;

/// <summary>
/// Writes settlement entries to the <c>settlement_ledger</c> table. One <c>INSERT ... ON CONFLICT
/// DO NOTHING</c> per entry, keyed on (device, service, interval start) - the same idempotency
/// shape <c>Vpp.Ingest.Storage.TimescaleTelemetryStore</c> uses, so a restart mid-interval that
/// recomputes and re-appends the same entry never creates a duplicate row.
/// </summary>
internal sealed class TimescaleSettlementLedger(NpgsqlDataSource dataSource) : ISettlementLedger
{
    private const string UpsertSql = """
        INSERT INTO settlement_ledger
            (device_id, service, interval_start_seconds, interval_duration_seconds,
             customer_share_usd, vpp_share_usd)
        VALUES ($1, $2, $3, $4, $5, $6)
        ON CONFLICT (device_id, service, interval_start_seconds) DO NOTHING;
        """;

    public async Task AppendAsync(LedgerEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);

        NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
#pragma warning disable CA2100 // UpsertSql is this file's own constant, never external input.
            NpgsqlCommand command = new(UpsertSql, connection);
#pragma warning restore CA2100
            try
            {
                command.Parameters.Add(new NpgsqlParameter { Value = (int)entry.DeviceId });
                command.Parameters.Add(new NpgsqlParameter { Value = entry.Service });
                command.Parameters.Add(new NpgsqlParameter { Value = entry.IntervalStartSeconds });
                command.Parameters.Add(new NpgsqlParameter { Value = (int)entry.IntervalDurationSeconds });
                command.Parameters.Add(new NpgsqlParameter { Value = entry.CustomerShareUsd });
                command.Parameters.Add(new NpgsqlParameter { Value = entry.VppShareUsd });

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
