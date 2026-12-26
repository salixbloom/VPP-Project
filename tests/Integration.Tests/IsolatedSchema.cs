using Npgsql;

namespace Integration.Tests;

/// <summary>
/// Gives a test its own schema, so tests can share one database container without seeing each
/// other's rows.
/// </summary>
internal static class IsolatedSchema
{
    /// <summary>Creates <paramref name="schemaName"/> and returns connections that write to it.</summary>
    /// <param name="db">The shared database.</param>
    /// <param name="schemaName">A fixed literal, never external input.</param>
    /// <param name="ct">Cancels the creation.</param>
    public static async Task<NpgsqlDataSource> CreateAsync(TimescaleContainer db, string schemaName, CancellationToken ct)
    {
        await using (NpgsqlConnection admin = new(db.ConnectionString))
        {
            await admin.OpenAsync(ct);
#pragma warning disable CA2100 // See schemaName.
            await using NpgsqlCommand create = new($"CREATE SCHEMA IF NOT EXISTS \"{schemaName}\";", admin);
#pragma warning restore CA2100
            await create.ExecuteNonQueryAsync(ct);
        }

        // "public" stays on the path because TimescaleDB's own functions (create_hypertable,
        // by_range) live there.
        return new NpgsqlDataSourceBuilder(db.ConnectionString)
        {
            ConnectionStringBuilder = { SearchPath = $"{schemaName},public" },
        }.Build();
    }
}
