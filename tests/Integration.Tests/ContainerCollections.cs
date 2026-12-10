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
