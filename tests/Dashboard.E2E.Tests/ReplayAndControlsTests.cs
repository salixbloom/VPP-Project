using System.Net.Http.Json;
using Aspire.Hosting.Testing;
using EndToEnd.Tests;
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
    ICollectionFixture<AppHostFixture>, ICollectionFixture<BrowserFixture>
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

    private readonly AppHostFixture _app;
    private readonly BrowserFixture _browser;

    public ReplayAndControlsTests(AppHostFixture app, BrowserFixture browser)
    {
        _app = app;
        _browser = browser;
    }

    /// <summary>
    /// Opens the dashboard, waits for the circuit to actually become interactive, and switches to
    /// the named tab - the map stays visible regardless, but every other view (Fleet by default)
    /// only exists in the DOM while its own tab is active.
    /// </summary>
    private async Task<IPage> OpenDashboardAsync(string tab)
    {
        using HttpClient dashboardClient = _app.App.CreateHttpClient("dashboard");
        IPage page = await _browser.Browser.NewPageAsync();
        await page.GotoAsync(dashboardClient.BaseAddress!.ToString());
        await page.Locator("#fleet-map").WaitForAsync();

        // OnAfterRender only runs once Blazor has connected. Static prerendered fleet data
        // alone cannot prove the tab buttons are ready to handle clicks.
        await page.Locator("nav[data-interactive=true]").WaitForAsync(new() { Timeout = 30_000 });

        await page.GetByRole(AriaRole.Tab, new() { Name = tab, Exact = true }).ClickAsync();

        return page;
    }

    [Fact]
    public async Task Map_receives_live_registered_homes_and_remains_visible_across_tabs()
    {
        IPage page = await OpenDashboardAsync("Fleet");
        try
        {
            await page.WaitForFunctionAsync(
                "() => typeof window.__fleetMapPointCountForTest === 'function' && window.__fleetMapPointCountForTest() === 2",
                null, new() { Timeout = 30_000 });
            await Expect(page.Locator("section[aria-label=Fleet]")).ToContainTextAsync("Devices: 2", GenerousTimeout);
            await page.GetByRole(AriaRole.Tab, new() { Name = "Controls", Exact = true }).ClickAsync();
            await Expect(page.Locator("section[aria-label=Controls]")).ToBeVisibleAsync();
            await Expect(page.Locator("#fleet-map")).ToBeVisibleAsync();
            await Expect(page.Locator("#fleet-map-legend")).ToContainTextAsync("Sending power");
            await page.Locator("#fleet-map-mode").SelectOptionAsync("dispatch");
            await Expect(page.Locator("#fleet-map-legend")).ToContainTextAsync("On a VPP call");
            await Expect(page.Locator("#fleet-map-status")).ToContainTextAsync("Homes: 2", GenerousTimeout);

            // The theme reaches the page and the map's key at once, and this browser remembers it.
            ILocator site = page.Locator("html");
            ILocator swatch = page.Locator("#fleet-map-legend .swatch").First;
            await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
            await Expect(site).ToHaveAttributeAsync("data-theme", "day");
            await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
            await Expect(site).ToHaveAttributeAsync("data-theme", "night");
            await Expect(swatch).ToHaveCSSAsync("background-color", "rgb(242, 166, 51)");
            await page.GetByRole(AriaRole.Tab, new() { Name = "Settings", Exact = true }).ClickAsync();
            await Expect(page.GetByLabel("Color theme")).ToHaveValueAsync("auto");
            await page.GetByLabel("Color theme").SelectOptionAsync("day");
            await Expect(site).ToHaveAttributeAsync("data-theme", "day");
            await Expect(swatch).ToHaveCSSAsync("background-color", "rgb(176, 94, 0)");
            await page.ReloadAsync();
            await page.Locator("nav[data-interactive=true]").WaitForAsync(new() { Timeout = 30_000 });
            await Expect(site).ToHaveAttributeAsync("data-theme", "day");
            await page.GetByRole(AriaRole.Tab, new() { Name = "Settings", Exact = true }).ClickAsync();
            await Expect(page.GetByLabel("Color theme")).ToHaveValueAsync("day");
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    [Fact]
    public async Task Pause_and_resume_round_trip_through_a_real_Sim_Host()
    {
        IPage page = await OpenDashboardAsync("Controls");
        try
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Pause", Exact = true }).ClickAsync();
            await Expect(page.Locator("body")).ToContainTextAsync("Paused", GenerousTimeout);
            await Expect(page.Locator("section[aria-label=Controls]")).ToContainTextAsync("Command accepted", GenerousTimeout);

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
        IPage page = await OpenDashboardAsync("Controls");
        try
        {
            // "comms outage" alone would match trivially: the button labels "Inject comms
            // outage"/"End comms outage" contain that substring regardless of real status, so the
            // dynamic status span's own "Comms: outage" text (SimControls.razor) is what actually
            // proves the round trip, not just that the page rendered its static buttons.
            await page.GetByRole(AriaRole.Button, new() { Name = "Start outage" }).ClickAsync();
            await Expect(page.Locator("body")).ToContainTextAsync("Comms: outage", GenerousTimeout);
            await Expect(page.Locator("#stale-data")).ToContainTextAsync("No current readings", new() { Timeout = 30_000 });

            await page.GetByRole(AriaRole.Button, new() { Name = "End outage" }).ClickAsync();
            await Expect(page.Locator("body")).Not.ToContainTextAsync("Comms: outage", GenerousTimeout);
            await Expect(page.Locator("#stale-data")).ToHaveCountAsync(0, new() { Timeout = 30_000 });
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

        IPage page = await OpenDashboardAsync("Replay");
        try
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Load", Exact = true }).ClickAsync();

            await Expect(page.Locator("body")).ToContainTextAsync("Readings in range:", GenerousTimeout);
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
