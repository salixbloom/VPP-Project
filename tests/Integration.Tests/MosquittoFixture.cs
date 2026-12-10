using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// A real Mosquitto broker in a container, shared by every test class in the collection
/// (<c>PLAN.md</c> 0.6). One broker per test class would dominate the run time without testing
/// anything extra.
/// </summary>
public sealed class MosquittoFixture : IAsyncLifetime
{
    /// <summary>
    /// Mosquitto 2.x denies anonymous and non-local connections unless told otherwise, so the
    /// config is written into the container. Without it the broker starts and then refuses every
    /// client with "not authorised" - a failure that reads like a client bug.
    /// </summary>
    private const string Config = """
        listener 1883 0.0.0.0
        allow_anonymous true
        persistence false
        log_dest stdout
        """;

    /// <summary>
    /// Pinned to the same version the AppHost runs (<c>src/AppHost/Program.cs</c>). If these drift,
    /// this test stops exercising the broker the system actually uses.
    /// </summary>
    private const string Image = "eclipse-mosquitto:2.0";

    private const string ConfigPath = "/mosquitto/config/mosquitto.conf";

    private const int BrokerPort = 1883;

    private IContainer? _container;

    /// <summary>The host the broker is reachable on.</summary>
    public string Host => Container.Hostname;

    /// <summary>The mapped port. Docker assigns it, so it is not 1883.</summary>
    public int Port => Container.GetMappedPublicPort(BrokerPort);

    private IContainer Container =>
        _container ?? throw new InvalidOperationException("The fixture has not been initialised.");

    public async ValueTask InitializeAsync()
    {
        _container = new ContainerBuilder(Image)
            .WithResourceMapping(Encoding.UTF8.GetBytes(Config), FilePath.Of(ConfigPath))
            .WithPortBinding(BrokerPort, assignRandomHostPort: true)

            // Waiting on the log line rather than the port: the port accepts connections before
            // Mosquitto has finished reading its config, so a port-only wait can hand back a
            // broker that is still going to reject every client.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("mosquitto version 2.0"))
            .Build();

        await _container.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Shares one broker across every test class in the collection. Named "…Definition" because
/// CA1711 forbids a type name ending in "Collection".
/// </summary>
[CollectionDefinition(Name)]
public sealed class MosquittoCollectionDefinition : ICollectionFixture<MosquittoFixture>
{
    /// <summary>The collection name test classes reference.</summary>
    public const string Name = "mosquitto";
}
