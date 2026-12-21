using Npgsql;

namespace Vpp.Ingest.Storage;

/// <summary>
/// PLAN-phase2.md 4's "replay: scrub through a stored run." Decision 0053 already stores every
/// device reading durably in <c>device_readings</c>; this is the first thing that reads it back
/// rather than only writing it - <see cref="ITelemetryStore"/> stays write-only (decision 0066's
/// "no code path updates or deletes" reasoning is about mutation, not about why a read interface
/// doesn't exist yet), so the read side is its own interface instead of growing that one.
/// </summary>
internal interface ITelemetryHistoryReader
{
    Task<HistoryRange?> ReadRangeAsync(CancellationToken cancellationToken);
    /// <summary>Every reading with <c>fromSimTimeSeconds &lt;= sim_time_seconds &lt; toSimTimeSeconds</c>, ordered by time.</summary>
    Task<IReadOnlyList<DeviceReadingRow>> ReadAsync(
        long fromSimTimeSeconds, long toSimTimeSeconds, CancellationToken cancellationToken);
}

internal sealed record HistoryRange(long FirstSimTimeSeconds, long LastSimTimeSeconds);

internal sealed class TimescaleTelemetryHistoryReader(NpgsqlDataSource dataSource) : ITelemetryHistoryReader
{
    private const string SelectSql = """
        SELECT device_id, circuit_id, sim_time_seconds, power_kw, state_of_charge_fraction,
               temperature_c, is_heartbeat, under_dispatch
        FROM device_readings
        WHERE sim_time_seconds >= $1 AND sim_time_seconds < $2
        ORDER BY sim_time_seconds, device_id;
        """;

    public async Task<HistoryRange?> ReadRangeAsync(CancellationToken cancellationToken)
    {
        NpgsqlCommand command = dataSource.CreateCommand(
            "SELECT min(sim_time_seconds), max(sim_time_seconds) FROM device_readings;");
        try
        {
            NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                    && !await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)
                    ? new HistoryRange(reader.GetInt64(0), reader.GetInt64(1))
                    : null;
            }
            finally
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await command.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<DeviceReadingRow>> ReadAsync(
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

                List<DeviceReadingRow> rows = [];
                NpgsqlDataReader reader =
                    await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        rows.Add(new DeviceReadingRow(
                            DeviceId: (uint)reader.GetInt32(0),
                            CircuitId: (uint)reader.GetInt32(1),
                            SimTimeSeconds: reader.GetInt64(2),
                            PowerKw: reader.GetFloat(3),
                            StateOfChargeFraction: reader.GetFloat(4),
                            TemperatureC: reader.GetFloat(5),
                            IsHeartbeat: reader.GetBoolean(6),
                            UnderDispatch: reader.GetBoolean(7)));
                    }
                }
                finally
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }

                return rows;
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
