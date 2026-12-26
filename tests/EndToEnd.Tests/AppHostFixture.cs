using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EndToEnd.Tests;

/// <summary>
/// Starts the whole AppHost once - containers and all four services - and shares it across the
/// end-to-end tests (<c>PLAN.md</c> 0.6).
/// <para>
/// Shared because standing this up costs a Mosquitto container, a TimescaleDB container and four
/// processes. Per-test isolation would buy nothing here: the tests only read state, so they cannot
/// interfere with each other.
/// </para>
/// </summary>
public sealed class AppHostFixture : IAsyncLifetime
{
    /// <summary>
    /// Generous because it covers pulling two container images on a cold machine, starting
    /// Postgres, and four services building their first connection. A tight timeout here produces
    /// failures that look like product bugs and are not.
    /// </summary>
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The four services, each of which serves health endpoints over HTTP.</summary>
    public static readonly string[] ServiceNames =
        ["sim-host", "vpp-ingest", "market-sim", "dashboard"];

    /// <summary>
    /// Every resource that must be healthy before any test runs - the infrastructure included.
    /// <para>
    /// PLAN.md's Phase 0 exit criterion is that the AppHost "brings everything up healthy", so
    /// waiting only on the services would let a broken container pass unnoticed.
    /// </para>
    /// </summary>
    public static readonly string[] ResourceNames =
        ["mosquitto", "timescale", "telemetry", .. ServiceNames];

    private DistributedApplication? _app;

    /// <summary>The running application.</summary>
    public DistributedApplication App =>
        _app ?? throw new InvalidOperationException("The fixture has not been initialised.");

    public ValueTask InitializeAsync() => InitializeAsync([]);

    public async ValueTask InitializeAsync(string[] args)
    {
        HostLog log = new();
        HostLog.Current = log;
        try
        {
            await StartAsync(args, log);

            // Everything is healthy, so what was logged on the way here explains no later failure.
            log.Take();
        }
        catch
        {
            // No test has begun, so there is no test output to add this to.
            await Console.Out.WriteLineAsync($"The stack did not start. AppHost log:{Environment.NewLine}{log.Take()}");
            throw;
        }
    }

    private async Task StartAsync(string[] args, HostLog log)
    {
        IDistributedApplicationTestingBuilder builder =
            await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
                args, TestContext.Current.CancellationToken);

        builder.Services.AddLogging(logging => logging.ClearProviders()
            .AddProvider(log).SetMinimumLevel(LogLevel.Warning));

        _app = await builder.BuildAsync(TestContext.Current.CancellationToken);
        await _app.StartAsync(TestContext.Current.CancellationToken);

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(StartupTimeout);

        // PLAN.md 0.6: "wait for health". Every service must report healthy, not merely be
        // running - a process that started but cannot reach the broker is not a working system.
        foreach (string resource in ResourceNames)
        {
            await _app.ResourceNotifications.WaitForResourceHealthyAsync(resource, timeout.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }
}

/// <summary>
/// Shares one running AppHost across every end-to-end test class. Named "…Definition" because
/// CA1711 forbids a type name ending in "Collection".
/// </summary>
[CollectionDefinition(Name)]
public sealed class AppHostCollectionDefinition : ICollectionFixture<AppHostFixture>
{
    /// <summary>The collection name test classes reference.</summary>
    public const string Name = "apphost";
}
