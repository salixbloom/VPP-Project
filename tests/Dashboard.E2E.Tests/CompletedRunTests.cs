using System.Net;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using EndToEnd.Tests;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Dashboard.E2E.Tests;

/// <summary>A city whose whole run is over within seconds of the stack becoming healthy.</summary>
public sealed class CompletedRunFixture : IAsyncLifetime
{
    internal const int DurationSeconds = 30;

    private readonly string _scenarioPath = Path.GetTempFileName();

    internal AppHostFixture Host { get; } = new();

    public async ValueTask InitializeAsync()
    {
        await File.WriteAllTextAsync(_scenarioPath, JsonSerializer.Serialize(new
        {
            startUtc = "2024-01-01T00:00:00Z",
            durationSeconds = DurationSeconds,
            speed = 1,
            syntheticCity = new { homeCount = 6, circuitCount = 2, transformersPerCircuit = 1, homesPerTransformer = 3 },
        }), TestContext.Current.CancellationToken);
        await Host.InitializeAsync([$"--SIM_SCENARIO_PATH={_scenarioPath}"]);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Host.DisposeAsync();
        }
        finally
        {
            File.Delete(_scenarioPath);
        }
    }
}

[CollectionDefinition(Name)]
public sealed class CompletedRunCollectionDefinition :
    ICollectionFixture<CompletedRunFixture>, ICollectionFixture<BrowserFixture>
{
    public const string Name = "completed-run";
}

/// <summary>
/// Regression: Sim.Host used to exit when a scenario reached its duration, taking the control
/// endpoints with it. The dashboard then looked frozen and every command failed.
/// </summary>
[Trait("Category", "Playwright")]
[Collection(CompletedRunCollectionDefinition.Name)]
public sealed class CompletedRunTests(CompletedRunFixture city, BrowserFixture browser)
{
    [Fact]
    public async Task Dashboard_reports_a_completed_run_and_Sim_Host_keeps_answering()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient dashboard = city.Host.App.CreateHttpClient("dashboard");
        IPage page = await browser.Browser.NewPageAsync();
        try
        {
            await page.GotoAsync(dashboard.BaseAddress!.ToString());
            await page.Locator("nav[data-interactive=true]").WaitForAsync(new() { Timeout = 60_000 });

            // Visible from the default tab, since a stopped map is what looks like a freeze.
            await Expect(page.Locator("#run-complete")).ToContainTextAsync(
                $"Run complete at sim second {CompletedRunFixture.DurationSeconds}", new() { Timeout = 90_000 });

            await page.GetByRole(AriaRole.Tab, new() { Name = "Controls", Exact = true }).ClickAsync();
            ILocator controls = page.Locator("section[aria-label=Controls]");
            await Expect(controls).ToContainTextAsync("Status: Complete");
            await Expect(controls.GetByRole(AriaRole.Button, new() { Name = "Pause", Exact = true })).ToBeDisabledAsync();

            using HttpClient sim = city.Host.App.CreateHttpClient("sim-host");
            using HttpResponseMessage status = await sim.GetAsync(new Uri("/control", UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            using HttpResponseMessage command = await sim.PostAsync(new Uri("/control/pause", UriKind.Relative), null, ct);
            Assert.Equal(HttpStatusCode.Conflict, command.StatusCode);

            // The rest of the dashboard still works on the finished run.
            await page.GetByRole(AriaRole.Tab, new() { Name = "Fleet", Exact = true }).ClickAsync();
            await Expect(page.Locator("section[aria-label=Fleet]")).ToBeVisibleAsync();

            // A host that really is gone must produce an answer too. Aspire's proxy still accepts
            // the connection, so without a client timeout the click went unanswered for minutes.
            ExecuteCommandResult stopped = await city.Host.App.ResourceCommands
                .ExecuteCommandAsync("sim-host", KnownResourceCommands.StopCommand, ct);
            Assert.True(stopped.Success, stopped.Message);
            await page.GetByRole(AriaRole.Tab, new() { Name = "Controls", Exact = true }).ClickAsync();
            await Expect(controls).ToContainTextAsync("Status: unknown", new() { Timeout = 30_000 });
            await Expect(page.Locator("[data-bar=health]")).ToContainTextAsync("The simulation is not responding");
            await controls.GetByRole(AriaRole.Button, new() { Name = "Pause", Exact = true }).ClickAsync();
            await Expect(controls).ToContainTextAsync("Command failed", new() { Timeout = 30_000 });
        }
        finally
        {
            await page.CloseAsync();
        }
    }
}
