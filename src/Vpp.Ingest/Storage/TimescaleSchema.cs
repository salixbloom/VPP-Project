using Npgsql;

namespace Vpp.Ingest.Storage;

/// <summary>
/// Creates the two hypertables decision 0053 defines, idempotently. No migration framework yet:
/// one schema, one version, nothing to migrate between (decision 0053). Run once at startup before
/// either subscriber starts accepting messages.
/// </summary>
internal static class TimescaleSchema
{
    private const string CreateDeviceReadings = """
        CREATE TABLE IF NOT EXISTS device_readings (
            device_id INTEGER NOT NULL,
            circuit_id INTEGER NOT NULL,
            sim_time_seconds BIGINT NOT NULL,
            power_kw REAL NOT NULL,
            state_of_charge_fraction REAL NOT NULL,
            temperature_c REAL NOT NULL,
            is_heartbeat BOOLEAN NOT NULL,
            under_dispatch BOOLEAN NOT NULL,
            UNIQUE (device_id, sim_time_seconds)
        );
        """;

    private const string CreateMeterIntervals = """
        CREATE TABLE IF NOT EXISTS meter_intervals (
            home_id INTEGER NOT NULL,
            circuit_id INTEGER NOT NULL,
            interval_start_seconds BIGINT NOT NULL,
            interval_duration_seconds INTEGER NOT NULL,
            import_kwh DOUBLE PRECISION NOT NULL,
            export_kwh DOUBLE PRECISION NOT NULL,
            UNIQUE (home_id, interval_start_seconds)
        );
        """;

    // by_range's second argument is the chunk interval in the column's own units: seconds here,
    // not a SQL interval literal. One hour of sim time per chunk for the one-second telemetry
    // stream, one day for the five-minute meter stream - both comfortably below Timescale's
    // "a few hundred to a few thousand chunks per hypertable" sizing guidance for a one-year run.
    private const string CreateDeviceReadingsHypertable =
        "SELECT create_hypertable('device_readings', by_range('sim_time_seconds', 3600), if_not_exists => TRUE);";

    private const string CreateMeterIntervalsHypertable =
        "SELECT create_hypertable('meter_intervals', by_range('interval_start_seconds', 86400), if_not_exists => TRUE);";

    /// <summary>Creates both tables and their hypertables if they do not already exist.</summary>
    public static async Task EnsureCreatedAsync(
        NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        NpgsqlConnection connection =
            await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (string sql in (string[])
                [CreateDeviceReadings, CreateDeviceReadingsHypertable,
                    CreateMeterIntervals, CreateMeterIntervalsHypertable])
            {
                // Each statement is one of this file's own constants above, never anything
                // derived from external input, so building the command text this way carries
                // none of the injection risk CA2100 generically warns about.
#pragma warning disable CA2100
                NpgsqlCommand command = new(sql, connection);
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
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
