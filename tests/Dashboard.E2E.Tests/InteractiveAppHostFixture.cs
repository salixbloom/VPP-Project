using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Dashboard.E2E.Tests;

/// <summary>
/// Same wiring as <c>EndToEnd.Tests.AppHostFixture</c>, plus one override discovered while
/// building the Playwright tests: <c>dashboard</c>'s Blazor Server circuit never actually ran a
/// single render under the testing builder's default environment (confirmed directly - every
/// backend answered its own HTTP endpoints fine, but <c>Home.razor</c>'s status never left
/// "unknown" no matter how long a test waited). Forcing <c>ASPNETCORE_ENVIRONMENT=Development</c>
/// for this one resource resolved it. `EndToEnd.Tests.AppHostFixture` is left untouched because
/// its own tests only read plain HTTP endpoints, never a live interactive page.
/// </summary>
public sealed class InteractiveAppHostFixture : IAsyncLifetime
{
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(10);

    public static readonly string[] ResourceNames =
        ["mosquitto", "timescale", "telemetry", "sim-host", "vpp-ingest", "market-sim", "dashboard"];

    private DistributedApplication? _app;

    public DistributedApplication App =>
        _app ?? throw new InvalidOperationException("The fixture has not been initialised.");

    public async ValueTask InitializeAsync()
    {
        IDistributedApplicationTestingBuilder builder =
            await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
                TestContext.Current.CancellationToken);

        builder.Services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));

        IResourceWithEnvironment dashboard =
            builder.Resources.OfType<IResourceWithEnvironment>().Single(resource => resource.Name == "dashboard");
        builder.CreateResourceBuilder(dashboard).WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development");

        _app = await builder.BuildAsync(TestContext.Current.CancellationToken);
        await _app.StartAsync(TestContext.Current.CancellationToken);

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(StartupTimeout);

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
