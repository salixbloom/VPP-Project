using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Tests.Shared;

/// <summary>
/// A real Mosquitto broker in a container, shared across integration tests
/// (<c>PLAN.md</c> "Shared test infrastructure": container fixtures for Mosquitto and TimescaleDB).
/// <para>
/// Lives here rather than in one test project so every integration test talks to an identically
/// configured broker. The alternative - a fixture per project - is how two tests end up disagreeing
/// about whether anonymous connections are allowed, or which protocol version is in play.
/// </para>
/// <para>
/// Deliberately free of any xunit dependency: this type only starts and stops the container, and
/// each test framework binds it to its own lifetime (xunit does so via <c>IAsyncLifetime</c> in a
/// collection fixture). That keeps the fixture reusable if the test runner ever changes.
/// </para>
/// </summary>
public sealed class MosquittoFixture : IAsyncDisposable
{
    /// <summary>
    /// Mosquitto 2.x denies anonymous and non-local connections unless told otherwise, so the
    /// config is written into the container. Without it the broker starts, reports healthy, and
    /// then refuses every client with "not authorised" - a failure that reads like a client bug.
    /// </summary>
    private const string Config = """
        listener 1883 0.0.0.0
        allow_anonymous true
        persistence false
        set_tcp_nodelay true
        log_dest stdout
        """;

    /// <summary>
    /// Pinned to the same tag the AppHost runs (<c>src/AppHost/Program.cs</c>), and asserted equal
    /// by <c>Architecture.Tests</c>. If these drift, integration tests stop exercising the broker
    /// the system actually uses.
    /// </summary>
    public const string Image = "eclipse-mosquitto:2.0";

    private const string ConfigPath = "/mosquitto/config/mosquitto.conf";

    /// <summary>The port Mosquitto listens on inside the container.</summary>
    public const int BrokerPort = 1883;

    private IContainer? _container;

    /// <summary>The host the broker is reachable on.</summary>
    public string Host => Container.Hostname;

    /// <summary>The mapped port. Docker assigns it, so it is not <see cref="BrokerPort"/>.</summary>
    public int Port => Container.GetMappedPublicPort(BrokerPort);

    private IContainer Container =>
        _container ?? throw new InvalidOperationException(
            $"{nameof(MosquittoFixture)} has not been started. Call {nameof(StartAsync)} first.");

    /// <summary>Starts the broker and waits until it is ready to accept clients.</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_container is not null)
        {
            throw new InvalidOperationException(
                $"{nameof(MosquittoFixture)} is already started.");
        }

        _container = new ContainerBuilder(Image)
            .WithResourceMapping(Encoding.UTF8.GetBytes(Config), FilePath.Of(ConfigPath))
            .WithPortBinding(BrokerPort, assignRandomHostPort: true)

            // Waiting on the log line rather than the port: the port accepts connections before
            // Mosquitto has finished reading its config, so a port-only wait can hand back a broker
            // that is still going to reject every client.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("mosquitto version 2.0"))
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
