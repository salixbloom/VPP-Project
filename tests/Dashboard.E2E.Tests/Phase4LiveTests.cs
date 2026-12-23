using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Testing;
using Dashboard.Services;
using EndToEnd.Tests;
using Microsoft.Playwright;
using Shouldly;
using Sim.Core.Cities;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Dashboard.E2E.Tests;

public sealed class Phase4Fixture : IAsyncLifetime
{
    private string? _scenarioPath;
    internal AppHostFixture Host { get; } = new();
    internal int Homes { get; private set; } = 1000;
    internal string Product { get; } = Environment.GetEnvironmentVariable("VPP_PHASE4_PRODUCT") ?? "Capacity";

    public async ValueTask InitializeAsync()
    {
        string path = Path.Combine(RepositoryLocator.Root, "scenarios", "dashboard-test-1k.json");
        JsonObject scenario = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!.AsObject();
        bool hourly = Product is "DayAheadEnergy" or "Reserves";
        scenario["durationSeconds"] = hourly ? 9600 : 2400;
        scenario["speed"] = hourly ? 100 : 20;
        if (Environment.GetEnvironmentVariable("VPP_PHASE4_SPOKANE_CITY") is { Length: > 0 } cityPath)
        {
            Homes = CityFile.ReadFile(cityPath).HomeCount;
            scenario.Remove("syntheticCity");
            scenario["cityPath"] = cityPath;
            string gridPath = Path.Combine(Path.GetDirectoryName(cityPath)!, "grid.csv");
            if (File.Exists(gridPath))
            {
                scenario["gridPath"] = gridPath;
            }
        }

        _scenarioPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(_scenarioPath, scenario.ToJsonString(), TestContext.Current.CancellationToken);
        await Host.InitializeAsync([
            $"--SIM_SCENARIO_PATH={_scenarioPath}",
            $"--RULES_PROFILE={(Product == "UtilityEvent" ? "SpokaneToday" : "RtoBaaja2108")}",
            $"--LIVE_MARKET_PRODUCT={Product}", "--MARKET_MAX_CALLS=1", "--MARKET_DURATION_SECONDS=300",
            "--MARKET_LIMIT_KW=200", "--UTILITY_PEAK_KW=20",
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
public sealed class Phase4LiveCollectionDefinition : ICollectionFixture<Phase4Fixture>, ICollectionFixture<BrowserFixture>
{
    public const string Name = "phase4-live-and-replay";
}

[Trait("Category", "Playwright")]
[Collection(Phase4LiveCollectionDefinition.Name)]
public sealed class Phase4LiveTests(Phase4Fixture fixture, BrowserFixture browser)
{
    [Fact]
    public async Task All_live_and_recorded_views_show_a_real_automatic_market_call()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient dashboard = fixture.Host.App.CreateHttpClient("dashboard");
        using HttpClient ingest = fixture.Host.App.CreateHttpClient("vpp-ingest");
        IPage page = await browser.Browser.NewPageAsync();
        try
        {
            await page.GotoAsync(dashboard.BaseAddress!.ToString());
            await page.Locator("nav[data-interactive=true]").WaitForAsync(new() { Timeout = 120_000 });
            await TabAsync(page, "Events");
            await page.WaitForFunctionAsync(
                "count => typeof window.__fleetMapMeasuredCountForTest === 'function' && window.__fleetMapMeasuredCountForTest() === count",
                fixture.Homes, new() { Timeout = 360_000 });
            ILocator events = page.Locator("section[aria-label=Events]");
            await Expect(events.Locator("tbody tr").First).ToContainTextAsync("Measured", new() { Timeout = 600_000 });
            LiveEventFeedDto live = (await ingest.GetFromJsonAsync<LiveEventFeedDto>("/events", ct))!;
            LiveEventDto call = live.Events.Single();
            call.Market!.Product.ShouldBe(fixture.Product);
            call.TargetKw.ShouldBeLessThanOrEqualTo(call.Market.ForecastKw);
            call.IssuedCount.ShouldBeGreaterThan(0);
            call.AcknowledgedCount.ShouldBe(call.IssuedCount);
            call.AcceptedKw.ShouldNotBeNull();
            call.AcceptedKw.Value.ShouldBeGreaterThan(0f);
            call.MeteredHomes.ShouldBe(call.ExpectedHomes);
            call.MeasuredKwh.ShouldNotBeNull();
            call.MeasuredKwh.Value.ShouldBeGreaterThan(0m);
            await CaptureAsync(page, "events");

            await TabAsync(page, "Forecast");
            await Expect(page.Locator("tr[data-matched=true]").First).ToBeVisibleAsync(new() { Timeout = 120_000 });
            LiveForecastDto liveForecast = (await ingest.GetFromJsonAsync<LiveForecastDto>("/forecast", ct))!;
            liveForecast.Series.Any(series => series.Points.Any(point => point.P50Kw > 0 && point.ActualKw.HasValue
                && point.IssuedAtSeconds < point.SimTimeSeconds)).ShouldBeTrue();
            await TabAsync(page, "Money");
            await Expect(page.Locator("section[aria-label=Money]")).ToContainTextAsync("1 settled events", new() { Timeout = 120_000 });
            await CaptureAsync(page, "money");
            await TabAsync(page, "Health");
            await Expect(page.Locator("section[aria-label='System health']")).ToContainTextAsync("Telemetry batches received");
            await TabAsync(page, "Fleet");
            await Expect(page.Locator("section[aria-label=Fleet]")).ToContainTextAsync(
                fixture.Product == "UtilityEvent" ? "Utility event capacity" : "devices", new() { Timeout = 120_000 });
            await TabAsync(page, "Controls");
            await Expect(page.Locator("section[aria-label=Controls]")).ToContainTextAsync("Outdoor temperature");

            long complete = call.TriggerSimTimeSeconds + call.DurationSeconds;
            ReplayFrame recorded = await ReadFrameAfterAsync(dashboard, complete, ct);
            long latest = recorded.SimTimeSeconds;
            long[] times = (await dashboard.GetFromJsonAsync<long[]>("/replay/frames", ct))!;
            recorded.Map.Points.Count.ShouldBe(fixture.Homes);
            recorded.Map.Points.ShouldAllBe(point => point.Measured);
            recorded.Events.Events.Single().MeasuredKwh.ShouldBe(call.MeasuredKwh);
            recorded.Settlement.SettledEvents.ShouldBe(1);
            recorded.Ledger.ShouldNotBeEmpty();
            recorded.Ledger.Sum(entry => entry.CustomerShareUsd + entry.VppShareUsd).ShouldBe(recorded.Ledger.Sum(entry => entry.TotalUsd));
            recorded.Ingest.Batches.ShouldBeGreaterThan(0);
            recorded.Forecast.Series.Count.ShouldBeGreaterThan(0);
            recorded.Forecast.Series.Any(series => series.Points.Any(point => point.P50Kw > 0 && point.ActualKw.HasValue
                && point.IssuedAtSeconds < point.SimTimeSeconds)).ShouldBeTrue();
            recorded.Controls.ShouldNotBeNull();
            if (fixture.Product == "UtilityEvent")
            {
                recorded.Utility.ShouldNotBeNull();
                recorded.Utility.Circuits.Sum(circuit => circuit.AvailableKw).ShouldBeGreaterThan(0);
            }
            long earlier = times.Where(time => time < call.TriggerSimTimeSeconds).Max();
            ReplayFrame prior = (await dashboard.GetFromJsonAsync<ReplayFrame>($"/replay/frames/{earlier}", ct))!;
            prior.Ledger.ShouldBeEmpty();
            prior.Events.Events.ShouldAllBe(e => e.MeasuredKwh == null);

            await TabAsync(page, "Replay");
            ILocator selector = page.Locator("#replay-frame");
            await selector.SelectOptionAsync(latest.ToString(CultureInfo.InvariantCulture), new() { Timeout = 120_000 });
            await Expect(page.Locator("[data-replay-time]")).ToHaveAttributeAsync("data-replay-time",
                latest.ToString(CultureInfo.InvariantCulture), new() { Timeout = 120_000 });
            await Expect(page.Locator("#fleet-map-status")).ToContainTextAsync("Replay", new() { Timeout = 120_000 });
            await Expect(page.Locator("#fleet-map-status")).ToHaveAttributeAsync("data-sim-time", $"{recorded.Map.SimTimeSeconds}");
            await Expect(page.Locator("section[aria-label=Events]")).ToContainTextAsync("Measured");
            foreach (string view in (string[])["Fleet", "Forecast", "Money", "Health", "Controls"])
            {
                await page.GetByRole(AriaRole.Button, new() { Name = $"Recorded {view}", Exact = true }).ClickAsync();
                string label = view switch
                {
                    "Health" => "System health",
                    "Forecast" => "Forecast vs actual",
                    "Controls" => "Recorded controls",
                    _ => view,
                };
                ILocator recordedView = page.Locator($"section[aria-label=Replay] section[aria-label='{label}']");
                await Expect(recordedView).ToBeVisibleAsync(new() { Timeout = 120_000 });
                if (view == "Money")
                {
                    await Expect(recordedView).ToContainTextAsync("1 settled events");
                    await Expect(recordedView).ToContainTextAsync($"${recorded.Ledger.Sum(entry => entry.TotalUsd):F2}");
                }
            }

            await CaptureAsync(page, "replay");
            await selector.SelectOptionAsync(earlier.ToString(CultureInfo.InvariantCulture));
            await Expect(page.Locator("[data-replay-time]")).ToHaveAttributeAsync("data-replay-time",
                earlier.ToString(CultureInfo.InvariantCulture), new() { Timeout = 120_000 });
            await page.GetByRole(AriaRole.Button, new() { Name = "Recorded Money", Exact = true }).ClickAsync();
            await Expect(page.Locator("section[aria-label=Money]")).ToContainTextAsync("No settlement entries yet", new() { Timeout = 120_000 });
            await Expect(page.Locator("#fleet-map-status")).ToHaveAttributeAsync("data-sim-time", $"{prior.Map.SimTimeSeconds}");
            await CaptureAsync(page, "replay-before");
            await TabAsync(page, "Fleet");
            await Expect(page.Locator("#fleet-map-status")).Not.ToContainTextAsync("Replay");
            if (Environment.GetEnvironmentVariable("VPP_PHASE4_SCREENSHOTS") is { Length: > 0 } evidence)
            {
                await File.WriteAllTextAsync(Path.Combine(evidence, "acceptance.json"),
                    JsonSerializer.Serialize(new
                    {
                        fixture.Homes,
                        Call = call,
                        LaterFrame = latest,
                        EarlierFrame = earlier,
                        MeteredMapHomes = recorded.Map.Points.Count(point => point.Measured),
                        RecordedMoney = recorded.Ledger.Sum(entry => entry.TotalUsd),
                        RecordedForecastMatches = recorded.Forecast.Series.Sum(series =>
                            series.Points.Count(point => point.P50Kw.HasValue && point.ActualKw.HasValue)),
                    }), ct);
            }

            TestContext.Current.SendDiagnosticMessage(
                $"{fixture.Homes} measured homes; {call.Market.Product} {call.TargetKw:F2} kW, "
                + $"{call.AcknowledgedCount}/{call.IssuedCount} acknowledgements, "
                + $"{call.MeteredHomes}/{call.ExpectedHomes} meters, {call.MeasuredKwh:F2} kWh, "
                + $"archive frames {earlier} and {latest}, ledger {recorded.Ledger.Sum(entry => entry.TotalUsd):F4} USD");
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    private static Task TabAsync(IPage page, string tab) =>
        page.GetByRole(AriaRole.Tab, new() { Name = tab, Exact = true }).ClickAsync(new() { Timeout = 120_000 });

    private static async Task<ReplayFrame> ReadFrameAfterAsync(HttpClient dashboard, long threshold, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        do
        {
            long[] times = (await dashboard.GetFromJsonAsync<long[]>("/replay/frames", deadline.Token))!;
            if (times.Length > 0 && times[^1] >= threshold &&
                await dashboard.GetFromJsonAsync<ReplayFrame>($"/replay/frames/{times[^1]}", deadline.Token) is { } frame &&
                frame.Settlement.SettledEvents == 1 && frame.Events.Events.Any(e => e.MeasuredKwh.HasValue))
            {
                return frame;
            }
        }
        while (await timer.WaitForNextTickAsync(deadline.Token));

        throw new InvalidOperationException("The replay archive did not record the completed and settled call.");
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        if (Environment.GetEnvironmentVariable("VPP_PHASE4_SCREENSHOTS") is { Length: > 0 } directory)
        {
            await page.ScreenshotAsync(new() { Path = Path.Combine(directory, $"{name}.png"), FullPage = true });
        }
    }
}
