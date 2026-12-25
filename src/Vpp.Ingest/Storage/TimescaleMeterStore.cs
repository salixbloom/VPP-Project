using Npgsql;
using NpgsqlTypes;
using ServiceDefaults;

namespace Vpp.Ingest.Storage;

/// <summary>Writes meter intervals to the <c>meter_intervals</c> hypertable. See
/// <see cref="TimescaleTelemetryStore"/>'s remarks; the write shape is identical, keyed on the
/// settlement data's own business key instead.</summary>
internal sealed class TimescaleMeterStore(NpgsqlDataSource dataSource) : IMeterStore
{
    private static readonly Stage InsertStage = StageTimings.Stage("database/4 insert meter intervals");

    private const string UpsertSql = """
        INSERT INTO meter_intervals
            (home_id, circuit_id, interval_start_seconds, interval_duration_seconds,
             import_kwh, export_kwh)
        SELECT * FROM unnest($1::integer[], $2::integer[], $3::bigint[], $4::integer[],
            $5::double precision[], $6::double precision[])
        ON CONFLICT (home_id, interval_start_seconds) DO NOTHING;
        """;

    public async Task WriteAsync(
        IReadOnlyList<MeterIntervalRow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        int n = rows.Count;
        var homeId = new int[n];
        var circuitId = new int[n];
        var start = new long[n];
        var duration = new int[n];
        var importKwh = new double[n];
        var exportKwh = new double[n];

        for (int i = 0; i < n; i++)
        {
            MeterIntervalRow row = rows[i];
            homeId[i] = (int)row.HomeId;
            circuitId[i] = (int)row.CircuitId;
            start[i] = row.IntervalStartSeconds;
            duration[i] = (int)row.IntervalDurationSeconds;
            importKwh[i] = row.ImportKwh;
            exportKwh[i] = row.ExportKwh;
        }

        NpgsqlConnection connection =
            await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
#pragma warning disable CA2100 // UpsertSql is this file's own constant, never external input.
            NpgsqlCommand command = new(UpsertSql, connection);
#pragma warning restore CA2100
            try
            {
                command.Parameters.Add(new NpgsqlParameter { Value = homeId, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
                command.Parameters.Add(new NpgsqlParameter { Value = circuitId, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
                command.Parameters.Add(new NpgsqlParameter { Value = start, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
                command.Parameters.Add(new NpgsqlParameter { Value = duration, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
                command.Parameters.Add(new NpgsqlParameter { Value = importKwh, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Double });
                command.Parameters.Add(new NpgsqlParameter { Value = exportKwh, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Double });

                using (InsertStage.Measure())
                {
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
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
