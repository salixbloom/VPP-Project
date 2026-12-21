using Contracts.V1;
using Npgsql;

namespace Vpp.Ingest.Storage;

internal interface IEventMeterReader
{
    Task<IReadOnlyList<MeterInterval>> ReadAsync(uint[] homeIds, long from, long to, CancellationToken ct);
}

internal sealed class EventMeterReader(NpgsqlDataSource dataSource) : IEventMeterReader
{
    private const string SelectSql = """
        SELECT home_id, interval_start_seconds, interval_duration_seconds, import_kwh, export_kwh
        FROM meter_intervals
        WHERE home_id = ANY($1) AND interval_start_seconds >= $2 AND interval_start_seconds < $3
        ORDER BY home_id, interval_start_seconds;
        """;

    public async Task<IReadOnlyList<MeterInterval>> ReadAsync(uint[] homeIds, long from, long to, CancellationToken ct)
    {
        using NpgsqlCommand command = dataSource.CreateCommand(SelectSql);
        command.Parameters.Add(new NpgsqlParameter { Value = homeIds.Select(id => (int)id).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = from });
        command.Parameters.Add(new NpgsqlParameter { Value = to });
        NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        try
        {
            List<MeterInterval> meters = [];
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                meters.Add(new MeterInterval
                {
                    HomeId = (uint)reader.GetInt32(0),
                    IntervalStartSeconds = reader.GetInt64(1),
                    IntervalDurationSeconds = (uint)reader.GetInt32(2),
                    ImportKwh = reader.GetDouble(3),
                    ExportKwh = reader.GetDouble(4),
                });
            }

            return meters;
        }
        finally
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }
    }
}
