using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Tests.Shared;

/// <summary>
/// A real TimescaleDB instance in a container, shared across integration tests
/// (<c>PLAN.md</c> "Shared test infrastructure").
/// <para>
/// TimescaleDB is PostgreSQL plus an extension, so this is a Postgres container on the Timescale
/// image. Phase 2 owns the schema; this fixture only guarantees a reachable, empty database with
/// the extension available, which is what a test needs in order to fail for a real reason rather
/// than because nothing was listening.
/// </para>
/// </summary>
public sealed class TimescaleFixture : IAsyncDisposable
{
    /// <summary>
    /// Pinned to the same tag the AppHost runs (<c>src/AppHost/Program.cs</c>). A floating tag
    /// would let a Postgres major version change arrive silently, which is exactly the kind of
    /// thing the container boundary in decision 0012 exists to prevent.
    /// </summary>
    public const string Image = "timescale/timescaledb:2.17.2-pg17";

    /// <summary>The port Postgres listens on inside the container.</summary>
    public const int DatabasePort = 5432;

    private const string DatabaseName = "telemetry";
    private const string UserName = "postgres";

    // Test-only credential for a throwaway container that is never reachable off this machine.
    // Not a secret: it is published here precisely so nobody mistakes it for one, and nothing in
    // src/ reads it.
    private const string Password = "postgres";

    private IContainer? _container;

    /// <summary>The host the database is reachable on.</summary>
    public string Host => Container.Hostname;

    /// <summary>The mapped port. Docker assigns it, so it is not <see cref="DatabasePort"/>.</summary>
    public int Port => Container.GetMappedPublicPort(DatabasePort);

    /// <summary>An Npgsql connection string for the ready database.</summary>
    public string ConnectionString =>
        $"Host={Host};Port={Port};Database={DatabaseName};Username={UserName};Password={Password}";

    private IContainer Container =>
        _container ?? throw new InvalidOperationException(
            $"{nameof(TimescaleFixture)} has not been started. Call {nameof(StartAsync)} first.");

    /// <summary>Starts the database and waits until it is accepting connections.</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_container is not null)
        {
            throw new InvalidOperationException(
                $"{nameof(TimescaleFixture)} is already started.");
        }

        _container = new ContainerBuilder(Image)
            .WithEnvironment("POSTGRES_DB", DatabaseName)
            .WithEnvironment("POSTGRES_USER", UserName)
            .WithEnvironment("POSTGRES_PASSWORD", Password)
            .WithPortBinding(DatabasePort, assignRandomHostPort: true)

            // POSTGRES_DB creates the database during initdb, so unlike the AppHost - which lets
            // Aspire run a CREATE DATABASE script afterwards - there is no window where the
            // database is missing and health checks log FATAL. See decision 0035.
            //
            // NOT waiting on the log line. The entrypoint starts Postgres once to run initdb,
            // logs "database system is ready to accept connections", then shuts it down and
            // restarts it - so that message appears while the database is about to disappear, and
            // matching it hands back a connection that is going to drop. Testcontainers 4.17 has
            // no "wait for the Nth occurrence" option, so the signal has to be something else.
            //
            // During initdb the server listens on a unix socket only (listen_addresses=''), so TCP
            // availability is reached only by the real run; pg_isready then confirms it is actually
            // answering rather than merely bound.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilInternalTcpPortIsAvailable(DatabasePort)
                .UntilCommandIsCompleted("pg_isready", "-U", UserName, "-d", DatabaseName))
            .Build();

        await _container.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
            _container = null;
        }
    }
}
