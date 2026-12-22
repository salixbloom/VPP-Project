using System.IO.Compression;
using System.Text.Json;
using Npgsql;

namespace Dashboard.Services;

/// <summary>Compressed, immutable operator frames, stored independently of the browser.</summary>
internal sealed class ReplayFrameStore(NpgsqlDataSource dataSource)
{
    internal static byte[] Encode(ReplayFrame frame)
    {
        using MemoryStream bytes = new();
        using (GZipStream compressed = new(bytes, CompressionLevel.Fastest, leaveOpen: true))
        {
            JsonSerializer.Serialize(compressed, frame);
        }

        return bytes.ToArray();
    }

    internal static ReplayFrame Decode(byte[] bytes)
    {
        using MemoryStream input = new(bytes);
        using GZipStream compressed = new(input, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<ReplayFrame>(compressed)
            ?? throw new InvalidDataException("An archived dashboard frame is empty.");
    }

    internal async Task EnsureCreatedAsync(CancellationToken ct)
    {
        using NpgsqlCommand command = dataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS dashboard_replay_frames (
                sim_time_seconds BIGINT PRIMARY KEY, frame BYTEA NOT NULL
            );
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async Task AppendAsync(ReplayFrame frame, CancellationToken ct)
    {
        using NpgsqlCommand command = dataSource.CreateCommand("""
            INSERT INTO dashboard_replay_frames (sim_time_seconds, frame) VALUES ($1, $2)
            ON CONFLICT (sim_time_seconds) DO NOTHING;
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = frame.SimTimeSeconds });
        command.Parameters.Add(new NpgsqlParameter { Value = Encode(frame) });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<long>> TimesAsync(CancellationToken ct)
    {
        using NpgsqlCommand command = dataSource.CreateCommand(
            "SELECT sim_time_seconds FROM dashboard_replay_frames ORDER BY sim_time_seconds;");
        NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        try
        {
            List<long> times = [];
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                times.Add(reader.GetInt64(0));
            }

            return times;
        }
        finally
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal async Task<ReplayFrame?> ReadAsync(long time, CancellationToken ct)
    {
        using NpgsqlCommand command = dataSource.CreateCommand(
            "SELECT frame FROM dashboard_replay_frames WHERE sim_time_seconds = $1;");
        command.Parameters.Add(new NpgsqlParameter { Value = time });
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is byte[] bytes ? Decode(bytes) : null;
    }
}
