using Npgsql;
using Shouldly;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// Exercises the TimescaleDB container fixture from <c>Tests.Shared</c>
/// (<c>PLAN.md</c> 0.7, "Shared test infrastructure").
/// <para>
/// These tests are about the <i>fixture</i>, not about any schema - Phase 2 owns the schema. Their
/// job is to establish that when a Phase 2 test fails, it failed for a real reason and not because
/// the container handed back a database that was not ready. Without them the fixture's wait
/// strategy would be an untested assumption, and a flaky one at that: the obvious log-line wait is
/// actively wrong for this image.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection(TimescaleCollectionDefinition.Name)]
public sealed class TimescaleFixtureTests
{
    private readonly TimescaleContainer _db;

    public TimescaleFixtureTests(TimescaleContainer db) => _db = db;

    [Fact]
    public async Task The_database_accepts_connections_as_soon_as_the_fixture_returns()
    {
        // No retry loop on purpose. The fixture's contract is that the database is usable when
        // StartAsync returns; a retry here would hide a premature wait strategy, which is exactly
        // the bug this test exists to catch.
        await using NpgsqlConnection connection = new(_db.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        await using NpgsqlCommand command = new("SELECT 1;", connection);
        object? result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(1);
    }

    /// <summary>
    /// The database named in the connection string must be the one that exists. Decision 0035
    /// records how easily this goes wrong: under Aspire the database is created by a script that
    /// runs after the server starts, so there is a window where connecting fails with
    /// 'database "telemetry" does not exist'. The fixture uses <c>POSTGRES_DB</c> instead, which
    /// creates it during initdb, and this asserts that difference actually holds.
    /// </summary>
    [Fact]
    public async Task The_telemetry_database_exists_and_is_the_one_connected_to()
    {
        await using NpgsqlConnection connection = new(_db.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        await using NpgsqlCommand command = new("SELECT current_database();", connection);
        object? result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        result.ShouldBe("telemetry");
    }

    /// <summary>
    /// It must be TimescaleDB, not plain PostgreSQL. Phase 2 depends on hypertables, so an image
    /// swap that quietly dropped the extension would surface much later as a confusing failure.
    /// </summary>
    [Fact]
    public async Task The_timescaledb_extension_is_available()
    {
        await using NpgsqlConnection connection = new(_db.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        await using NpgsqlCommand command = new(
            "SELECT count(*) FROM pg_available_extensions WHERE name = 'timescaledb';",
            connection);

        object? result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(1, "the image must provide the timescaledb extension");
    }
}
