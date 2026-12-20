using Npgsql;
using Vpp.Settlement;

namespace Market.Sim.Storage;

/// <summary>Reads <c>settlement_ledger</c> back for PLAN-phase2.md 4's Money view.</summary>
internal sealed class TimescaleSettlementLedgerReader(NpgsqlDataSource dataSource) : ISettlementLedgerReader
{
    private const string SelectSql = """
        SELECT device_id, service, interval_start_seconds, interval_duration_seconds,
               customer_share_usd, vpp_share_usd
        FROM settlement_ledger
        WHERE interval_start_seconds >= $1 AND interval_start_seconds < $2
        ORDER BY interval_start_seconds;
        """;

    public async Task<IReadOnlyList<LedgerEntry>> ReadAsync(
        long fromSimTimeSeconds, long toSimTimeSeconds, CancellationToken cancellationToken)
    {
        if (toSimTimeSeconds < fromSimTimeSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(toSimTimeSeconds), toSimTimeSeconds, "Must not precede fromSimTimeSeconds.");
        }

        NpgsqlConnection connection =
            await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
#pragma warning disable CA2100 // SelectSql is this file's own constant, never external input.
            NpgsqlCommand command = new(SelectSql, connection);
#pragma warning restore CA2100
            try
            {
                command.Parameters.Add(new NpgsqlParameter { Value = fromSimTimeSeconds });
                command.Parameters.Add(new NpgsqlParameter { Value = toSimTimeSeconds });

                List<LedgerEntry> entries = [];
                NpgsqlDataReader reader =
                    await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        entries.Add(new LedgerEntry(
                            DeviceId: (uint)reader.GetInt32(0),
                            Service: reader.GetString(1),
                            IntervalStartSeconds: reader.GetInt64(2),
                            IntervalDurationSeconds: (uint)reader.GetInt32(3),
                            CustomerShareUsd: reader.GetDecimal(4),
                            VppShareUsd: reader.GetDecimal(5)));
                    }
                }
                finally
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }

                return entries;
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
