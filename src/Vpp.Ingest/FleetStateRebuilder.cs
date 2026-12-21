using Npgsql;
using Vpp.Fleet;

namespace Vpp.Ingest;

/// <summary>
/// Seeds <see cref="FleetState"/> from TimescaleDB at startup - decision 0054's restart rebuild.
/// Reads exactly the latest row per device that decision 0053 persisted; a device with no row yet
/// is left unseeded ("unknown"), not fabricated as zero.
/// </summary>
internal static class FleetStateRebuilder
{
    private const string LatestPerDeviceSql = """
        SELECT DISTINCT ON (device_id) device_id, sim_time_seconds, power_kw,
            state_of_charge_fraction, temperature_c, under_dispatch
        FROM device_readings
        ORDER BY device_id, sim_time_seconds DESC;
        """;

    public static async Task RebuildAsync(
        NpgsqlDataSource dataSource, FleetState fleetState, CancellationToken cancellationToken)
    {
        NpgsqlConnection connection =
            await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            NpgsqlCommand command = new(LatestPerDeviceSql, connection);
            try
            {
                NpgsqlDataReader reader =
                    await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        fleetState.Seed(
                            deviceId: (uint)reader.GetInt32(0),
                            simTimeSeconds: reader.GetInt64(1),
                            powerKw: reader.GetFloat(2),
                            stateOfChargeFraction: reader.GetFloat(3),
                            temperatureC: reader.GetFloat(4),
                            underDispatch: reader.GetBoolean(5));
                    }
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
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
