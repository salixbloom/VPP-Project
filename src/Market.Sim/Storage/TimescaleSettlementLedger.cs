using Npgsql;
using Vpp.Settlement;

namespace Market.Sim.Storage;

/// <summary>
/// Writes settlement entries to the <c>settlement_ledger</c> table. One <c>INSERT ... ON CONFLICT
/// DO NOTHING</c> per batch, keyed on (device, service, interval start) - the same idempotency
/// shape <c>Vpp.Ingest.Storage.TimescaleTelemetryStore</c> uses, so a restart mid-interval that
/// recomputes and re-appends the same entry never creates a duplicate row.
/// </summary>
internal sealed class TimescaleSettlementLedger(NpgsqlDataSource dataSource) : ISettlementLedger
{
    private const string UpsertSql = """
        INSERT INTO settlement_ledger
            (device_id, service, interval_start_seconds, interval_duration_seconds,
             customer_share_usd, vpp_share_usd)
        SELECT * FROM unnest($1::integer[], $2::text[], $3::bigint[], $4::integer[],
            $5::numeric[], $6::numeric[])
        ON CONFLICT (device_id, service, interval_start_seconds) DO NOTHING;
        """;

    public Task AppendAsync(LedgerEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return AppendBatchAsync([entry], cancellationToken);
    }

    /// <summary>Writes every entry for an event atomically in a single idempotent statement.</summary>
    internal async Task AppendBatchAsync(IReadOnlyList<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
#pragma warning disable CA2100 // UpsertSql is this file's own constant, never external input.
            NpgsqlCommand command = new(UpsertSql, connection);
#pragma warning restore CA2100
            try
            {
                command.Parameters.Add(new NpgsqlParameter { Value = entries.Select(entry => (int)entry.DeviceId).ToArray() });
                command.Parameters.Add(new NpgsqlParameter { Value = entries.Select(entry => entry.Service).ToArray() });
                command.Parameters.Add(new NpgsqlParameter { Value = entries.Select(entry => entry.IntervalStartSeconds).ToArray() });
                command.Parameters.Add(new NpgsqlParameter { Value = entries.Select(entry => (int)entry.IntervalDurationSeconds).ToArray() });
                command.Parameters.Add(new NpgsqlParameter { Value = entries.Select(entry => entry.CustomerShareUsd).ToArray() });
                command.Parameters.Add(new NpgsqlParameter { Value = entries.Select(entry => entry.VppShareUsd).ToArray() });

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
