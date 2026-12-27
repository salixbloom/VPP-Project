using Microsoft.Extensions.Configuration;
using MQTTnet;
using MQTTnet.Formatter;
using Tests.Shared;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// Binds the framework-free fixtures in <c>Tests.Shared</c> to xunit's collection lifetime.
/// <para>
/// The shared fixtures take no xunit dependency, so this thin adapter is the only place the test
/// framework is named - which is what lets the same fixtures serve a different runner later. They
/// are held by composition rather than inheritance because they are sealed, and sealing them is the
/// right default for a type nobody should be extending.
/// </para>
/// <para>
/// One container per collection, not per class: starting a broker or a database costs seconds and
/// these tests only read from them.
/// </para>
/// </summary>
public sealed class MosquittoContainer : IAsyncLifetime
{
    private readonly MosquittoFixture _fixture = new();

    /// <summary>The host the broker is reachable on.</summary>
    public string Host => _fixture.Host;

    /// <summary>The mapped broker port.</summary>
    public int Port => _fixture.Port;

    /// <summary>
    /// Settings that point a service at this broker, plus any <paramref name="extra"/> ones. A new
    /// instance per call, because some tests change theirs.
    /// </summary>
    internal IConfiguration Configuration(params KeyValuePair<string, string?>[] extra) => new ConfigurationBuilder()
        .AddInMemoryCollection([
            new("MQTT_BROKER_HOST", Host),
            new("MQTT_BROKER_PORT", Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            .. extra,
        ])
        .Build();

    /// <summary>A client connected to this broker, which the caller disposes.</summary>
    internal async Task<IMqttClient> ConnectClientAsync(string clientId, CancellationToken ct)
    {
        IMqttClient client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithTcpServer(Host, Port)
                .WithClientId(clientId)
                .WithCleanSession()
                .WithProtocolVersion(MqttProtocolVersion.V500)
                .Build(),
            ct);
        return client;
    }

    /// <inheritdoc />
    public ValueTask InitializeAsync() => new(_fixture.StartAsync(TestContext.Current.CancellationToken));

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _fixture.DisposeAsync();
}

/// <summary>xunit lifetime wrapper for <see cref="TimescaleFixture"/>.</summary>
public sealed class TimescaleContainer : IAsyncLifetime
{
    private readonly TimescaleFixture _fixture = new();

    /// <summary>The host the database is reachable on.</summary>
    public string Host => _fixture.Host;

    /// <summary>The mapped database port.</summary>
    public int Port => _fixture.Port;

    /// <summary>An Npgsql connection string for the ready database.</summary>
    public string ConnectionString => _fixture.ConnectionString;

    /// <inheritdoc />
    public ValueTask InitializeAsync() => new(_fixture.StartAsync(TestContext.Current.CancellationToken));

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _fixture.DisposeAsync();
}

/// <summary>
/// Shares one broker across every test class in the collection. Named "…Definition" because CA1711
/// forbids a type name ending in "Collection".
/// </summary>
[CollectionDefinition(Name)]
public sealed class MosquittoCollectionDefinition : ICollectionFixture<MosquittoContainer>
{
    /// <summary>The collection name test classes reference.</summary>
    public const string Name = "mosquitto";
}

/// <summary>Shares one TimescaleDB instance across every test class in the collection.</summary>
[CollectionDefinition(Name)]
public sealed class TimescaleCollectionDefinition : ICollectionFixture<TimescaleContainer>
{
    /// <summary>The collection name test classes reference.</summary>
    public const string Name = "timescale";
}
