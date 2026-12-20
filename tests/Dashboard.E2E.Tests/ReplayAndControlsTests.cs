using System.Net.Http.Json;
using Aspire.Hosting.Testing;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Dashboard.E2E.Tests;

/// <summary>
/// Its own collection, isolated from <c>EndToEnd.Tests.AppHostCollectionDefinition</c> and from
/// <see cref="Dashboard.E2E.Tests.DashboardLoadTests"/>' own collection: this test clicks Pause
/// and injects a comms outage against a real, running stub, which would corrupt any other test
/// reading the same instance's sim time or publish counters concurrently.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ReplayAndControlsCollectionDefinition :
    ICollectionFixture<InteractiveAppHostFixture>, ICollectionFixture<BrowserFixture>
{
    public const string Name = "replay-and-controls";
}

/// <summary>
/// <c>PLAN-phase2.md</c> 4's "Playwright: replay and controls work" - against the full, real
/// Aspire stack (its own isolated instance, not the one <c>EndToEnd.Tests</c> shares), driving the
/// actual Blazor Server page with a real browser: button clicks go through Blazor Server's own
/// circuit, to <c>SimControls.razor</c>'s <c>BackendClient</c>, to a real HTTP POST against
/// <c>Sim.Host</c>'s <c>/control/*</c>, and the next 1 s poll tick reflects it back in the DOM.
/// </summary>
[Trait("Category", "Playwright")]
[Collection(ReplayAndControlsCollectionDefinition.Name)]
public sealed class ReplayAndControlsTests
{
    /// <summary>
    /// Generous on purpose: <c>Home.razor</c>'s first poll runs immediately on init, but it is a
    /// real HTTP round trip to a real, separately-orchestrated process, and this fixture's own
    /// resource-health wait only proves each service's <c>/health</c> answered, not that every
    /// cross-service call is already fast. A tight default (Playwright's is 5 s) turned a slow
    /// first round trip into a false failure during development of this test.
    /// </summary>
    private static readonly LocatorAssertionsToContainTextOptions GenerousTimeout = new() { Timeout = 30_000 };

    private readonly InteractiveAppHostFixture _app;
    private readonly BrowserFixture _browser;

    public ReplayAndControlsTests(InteractiveAppHostFixture app, BrowserFixture browser)
    {
        _app = app;
        _browser = browser;
    }

    private async Task<IPage> OpenDashboardAsync()
    {
        using HttpClient dashboardClient = _app.App.CreateHttpClient("dashboard");
        IPage page = await _browser.Browser.NewPageAsync();
        await page.GotoAsync(dashboardClient.BaseAddress!.ToString());
        await page.Locator("#fleet-map").WaitForAsync();

        // Wait for the circuit to actually become interactive before returning - a click (or any
        // other interaction) against the static prerendered markup, before Blazor Server's
        // circuit attaches, does nothing, and nothing ever replays it once the circuit does
        // attach. "Running" is the first real sign the circuit is live and SimControls has its
        // first real Status (the sim starts unpaused, so this is never a false negative).
        await Expect(page.Locator("body")).ToContainTextAsync("Running", GenerousTimeout);
        return page;
    }

    [Fact]
    public async Task Pause_and_resume_round_trip_through_a_real_Sim_Host()
    {
        IPage page = await OpenDashboardAsync();
        try
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Pause", Exact = true }).ClickAsync();
            await Expect(page.Locator("body")).ToContainTextAsync("Paused", GenerousTimeout);

            await page.GetByRole(AriaRole.Button, new() { Name = "Resume", Exact = true }).ClickAsync();
            await Expect(page.Locator("body")).ToContainTextAsync("Running", GenerousTimeout);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Injecting_a_comms_outage_is_reflected_in_the_controls_status()
    {
        IPage page = await OpenDashboardAsync();
        try
        {
            // "comms outage" alone would match trivially: the button labels "Inject comms
            // outage"/"End comms outage" contain that substring regardless of real status, so the
            // dynamic status span's own "· comms outage" text (SimControls.razor) is what actually
            // proves the round trip, not just that the page rendered its static buttons.
            await page.GetByRole(AriaRole.Button, new() { Name = "Inject comms outage" }).ClickAsync();
            await Expect(page.Locator("body")).ToContainTextAsync("· comms outage", GenerousTimeout);

            await page.GetByRole(AriaRole.Button, new() { Name = "End comms outage" }).ClickAsync();
            await Expect(page.Locator("body")).Not.ToContainTextAsync("· comms outage", GenerousTimeout);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Replay_loads_real_stored_readings_and_shows_a_scrubber()
    {
        // Wait on the real backend directly rather than assuming the fixture's own health-check
        // warmup already produced readings - a one-shot "Load" click in the browser has nothing
        // to retry against if it fires before any reading has been written.
        using HttpClient ingest = _app.App.CreateHttpClient("vpp-ingest");
        await PollUntilReadingsExistAsync(ingest, TestContext.Current.CancellationToken);

        IPage page = await OpenDashboardAsync();
        try
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Load", Exact = true }).ClickAsync();

            await Expect(page.Locator("body")).ToContainTextAsync("readings, sim time", GenerousTimeout);
            await Expect(page.Locator("input[type=range]")).ToHaveCountAsync(1);
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    private static async Task PollUntilReadingsExistAsync(HttpClient ingest, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));

        while (true)
        {
            IngestStats? stats = await ingest.GetFromJsonAsync<IngestStats>("/stats", deadline.Token);
            if (stats is { Readings: > 0 })
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300), deadline.Token);
        }
    }

    private sealed record IngestStats(long Batches, long Readings);
}
