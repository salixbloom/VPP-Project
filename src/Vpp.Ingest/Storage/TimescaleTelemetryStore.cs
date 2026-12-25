using Npgsql;
using NpgsqlTypes;
using ServiceDefaults;

namespace Vpp.Ingest.Storage;

/// <summary>
/// Writes device readings to the <c>device_readings</c> hypertable (decision 0053). One
/// <c>INSERT ... SELECT * FROM unnest(...) ON CONFLICT DO NOTHING</c> per flush: a single round
/// trip regardless of batch size, with the de-duplication decision 0053 chose over <c>COPY</c>.
/// </summary>
internal sealed class TimescaleTelemetryStore(NpgsqlDataSource dataSource) : ITelemetryStore
{
    private static readonly Stage PackStage = StageTimings.Stage("database/1 sort and pack readings");
    private static readonly Stage ConnectStage = StageTimings.Stage("database/2 wait for a connection");
    private static readonly Stage InsertStage = StageTimings.Stage("database/3 insert readings");

    private const string UpsertSql = """
        INSERT INTO device_readings
            (device_id, circuit_id, sim_time_seconds, power_kw, state_of_charge_fraction,
             temperature_c, is_heartbeat, under_dispatch)
        SELECT * FROM unnest($1::integer[], $2::integer[], $3::bigint[], $4::real[], $5::real[],
            $6::real[], $7::boolean[], $8::boolean[])
        ON CONFLICT (device_id, sim_time_seconds) DO NOTHING;
        """;

    public async Task WriteAsync(
        IReadOnlyList<DeviceReadingRow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        StageScope packing = PackStage.Measure();

        // Batches are written concurrently (decision 0084) and a redelivery can put one reading in two
        // of them. Adding rows in one common order keeps those writes from deadlocking.
        DeviceReadingRow[] ordered = [.. rows];
        Array.Sort(ordered, static (a, b) => a.DeviceId != b.DeviceId
            ? a.DeviceId.CompareTo(b.DeviceId) : a.SimTimeSeconds.CompareTo(b.SimTimeSeconds));

        int n = ordered.Length;
        var deviceId = new int[n];
        var circuitId = new int[n];
        var simTime = new long[n];
        var powerKw = new float[n];
        var soc = new float[n];
        var temperature = new float[n];
        var heartbeat = new bool[n];
        var underDispatch = new bool[n];

        for (int i = 0; i < n; i++)
        {
            DeviceReadingRow row = ordered[i];
            deviceId[i] = (int)row.DeviceId;
            circuitId[i] = (int)row.CircuitId;
            simTime[i] = row.SimTimeSeconds;
            powerKw[i] = row.PowerKw;
            soc[i] = row.StateOfChargeFraction;
            temperature[i] = row.TemperatureC;
            heartbeat[i] = row.IsHeartbeat;
            underDispatch[i] = row.UnderDispatch;
        }

        packing.Dispose();
        StageScope connecting = ConnectStage.Measure();
        NpgsqlConnection connection =
            await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        connecting.Dispose();
        try
        {
#pragma warning disable CA2100 // UpsertSql is this file's own constant, never external input.
            NpgsqlCommand command = new(UpsertSql, connection);
#pragma warning restore CA2100
            try
            {
                command.Parameters.Add(new NpgsqlParameter { Value = deviceId, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
                command.Parameters.Add(new NpgsqlParameter { Value = circuitId, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
                command.Parameters.Add(new NpgsqlParameter { Value = simTime, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
                command.Parameters.Add(new NpgsqlParameter { Value = powerKw, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Real });
                command.Parameters.Add(new NpgsqlParameter { Value = soc, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Real });
                command.Parameters.Add(new NpgsqlParameter { Value = temperature, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Real });
                command.Parameters.Add(new NpgsqlParameter { Value = heartbeat, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Boolean });
                command.Parameters.Add(new NpgsqlParameter { Value = underDispatch, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Boolean });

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
