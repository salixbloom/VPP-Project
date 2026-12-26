using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Testing;
using Dashboard.Services;
using EndToEnd.Tests;
using Microsoft.Playwright;
using Shouldly;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Dashboard.E2E.Tests;

public sealed class LiveViewsFixture : IAsyncLifetime
{
    private string? _scenarioPath;
    internal AppHostFixture Host { get; } = new();

    public async ValueTask InitializeAsync()
    {
        string scenario = Path.Combine(RepositoryLocator.Root, "scenarios", "dashboard-test-1k.json");
        JsonNode configured = JsonNode.Parse(await File.ReadAllTextAsync(scenario, TestContext.Current.CancellationToken))!;
        configured["syntheticCity"]!["homeCount"]!.GetValue<int>().ShouldBe(1000);
        // The same scenario, with shorter wall pacing for CI.
        configured["speed"] = 20;
        _scenarioPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(_scenarioPath, configured.ToJsonString(), TestContext.Current.CancellationToken);
        string dispatch = Path.Combine(RepositoryLocator.Root, "scenarios", "dashboard-test-dispatch.json");
        await Host.InitializeAsync([
            $"--SIM_SCENARIO_PATH={_scenarioPath}", $"--DISPATCH_SCHEDULE_PATH={dispatch}",
            "--RULES_PROFILE=RtoBaaja2108", "--LIVE_CAPACITY_SETTLEMENT=true",
            "--CAPACITY_PRICE_USD_PER_MW_DAY=300", "--CAPACITY_SHORTFALL_USD_PER_KW=0.01",
            "--CUSTOMER_SHARE_PERCENT=80",
        ]);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Host.DisposeAsync();
        }
        finally
        {
            if (_scenarioPath is not null)
            {
                File.Delete(_scenarioPath);
            }
        }
    }
}

[CollectionDefinition(Name)]
public sealed class LiveViewsCollectionDefinition : ICollectionFixture<LiveViewsFixture>, ICollectionFixture<BrowserFixture>
{
    public const string Name = "live-market-views";
}

[Trait("Category", "Playwright")]
[Collection(LiveViewsCollectionDefinition.Name)]
public sealed class LiveViewsTests(LiveViewsFixture fixture, BrowserFixture browser)
{
    [Fact]
    public async Task Thousand_home_city_shows_issued_forecasts_measured_events_and_settlement_ledger()
    {
        using HttpClient dashboard = fixture.Host.App.CreateHttpClient("dashboard");
        using HttpClient ingest = fixture.Host.App.CreateHttpClient("vpp-ingest");
        using HttpClient market = fixture.Host.App.CreateHttpClient("market-sim");
        IPage page = await browser.Browser.NewPageAsync();
        try
        {
            await page.GotoAsync(dashboard.BaseAddress!.ToString());
            await page.Locator("nav[data-interactive=true]").WaitForAsync(new() { Timeout = 60_000 });
            await page.WaitForFunctionAsync(
                "() => typeof window.__fleetMapPointCountForTest === 'function' && window.__fleetMapPointCountForTest() === 1000",
                null, new() { Timeout = 60_000 });

            // These homes stand on real plots, so real ground is under them, and plot borders once zoomed in.
            ILocator map = page.Locator("#fleet-map");
            await Expect(map).ToHaveAttributeAsync("data-terrain", "ready", new() { Timeout = 60_000 });
            await Expect(map).ToHaveAttributeAsync("data-plots", "none");
            await Expect(page.Locator("#fleet-map-ground")).ToBeVisibleAsync();
            // New readings redraw the homes every second, but the terrain only when the view moves: it is slow to draw.
            int draws = await page.EvaluateAsync<int>("() => window.__fleetMapTerrainDrawsForTest()");
            await page.WaitForFunctionAsync(
                """
                () => {
                    const time = Number(document.getElementById("fleet-map-status").dataset.simTime);
                    window.firstTime ??= time;
                    return time > window.firstTime;
                }
                """, null, new() { Timeout = 60_000 });
            (await page.EvaluateAsync<int>("() => window.__fleetMapTerrainDrawsForTest()")).ShouldBe(draws);
            for (int click = 0; click < 4; click++)
            {
                await page.GetByRole(AriaRole.Button, new() { Name = "Zoom in", Exact = true }).ClickAsync();
            }

            await Expect(map).ToHaveAttributeAsync("data-plots", "ready", new() { Timeout = 60_000 });
            (await page.EvaluateAsync<int>("() => window.__fleetMapTerrainDrawsForTest()")).ShouldBeGreaterThan(draws);
            await page.GetByRole(AriaRole.Button, new() { Name = "Reset map", Exact = true }).ClickAsync();

            await page.GetByRole(AriaRole.Tab, new() { Name = "Events", Exact = true }).ClickAsync();
            ILocator events = page.Locator("section[aria-label=Events]");
            await Expect(events.Locator("tr[data-event-start='600']")).ToContainTextAsync("Measured",
                new() { Timeout = 180_000 });
            await page.GetByRole(AriaRole.Tab, new() { Name = "Forecast", Exact = true }).ClickAsync();
            ILocator forecast = page.Locator("section[aria-label='Forecast vs actual']");
            await Expect(forecast.Locator("tr[data-matched=true]").First).ToBeVisibleAsync(new() { Timeout = 60_000 });
            LiveForecastDto observed = (await ingest.GetFromJsonAsync<LiveForecastDto>("/forecast", TestContext.Current.CancellationToken))!;
            observed.Series.Single(series => series.CircuitId == 0).Points
                .Any(point => point.P50Kw > 0 && point.ActualKw.HasValue && point.IssuedAtSeconds < point.SimTimeSeconds)
                .ShouldBeTrue();
            await ScreenshotAsync(page, "forecast");

            await page.GetByRole(AriaRole.Tab, new() { Name = "Events", Exact = true }).ClickAsync();
            await Expect(events.Locator("tr[data-event-start='1200']")).ToContainTextAsync("Measured",
                new() { Timeout = 180_000 });
            LiveEventFeedDto feed = (await ingest.GetFromJsonAsync<LiveEventFeedDto>("/events", TestContext.Current.CancellationToken))!;
            feed.Events.Count.ShouldBe(2);
            feed.Events.ShouldAllBe(e => e.MeasuredKwh.HasValue && e.MeteredHomes == e.ExpectedHomes
                && e.ExpectedHomes > 0 && e.IssuedCount > 0 && e.AcceptedKw > 0);
            feed.Events.Sum(e => e.MeasuredKwh!.Value).ShouldBeGreaterThan(0m);
            await ScreenshotAsync(page, "events");

            await page.GetByRole(AriaRole.Tab, new() { Name = "Money", Exact = true }).ClickAsync();
            ILocator money = page.Locator("section[aria-label=Money]");
            await Expect(money).ToContainTextAsync("Calls paid: 2", new() { Timeout = 60_000 });
            LedgerEntryDto[] ledger = (await market.GetFromJsonAsync<LedgerEntryDto[]>("/ledger?from=0&to=2401",
                TestContext.Current.CancellationToken))!;
            ledger.Where(entry => entry.Service == "Capacity").Select(entry => entry.IntervalStartSeconds).Distinct().Order()
                .ShouldBe([600L, 1200L]);
            ledger.Where(entry => entry.Service == "Capacity").Sum(entry => entry.TotalUsd).ShouldBeGreaterThan(0);
            decimal total = ledger.Sum(entry => entry.TotalUsd);
            await Expect(money.Locator("tfoot")).ToContainTextAsync($"${total:F2}");
            await ScreenshotAsync(page, "money");
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    private static async Task ScreenshotAsync(IPage page, string view)
    {
        if (Environment.GetEnvironmentVariable("VPP_LIVE_VIEWS_SCREENSHOTS") is { Length: > 0 } directory)
        {
            await page.ScreenshotAsync(new() { Path = Path.Combine(directory, $"{view}.png"), FullPage = true });
        }
    }
}
