using System.Text.Json;
using Aspire.Hosting.Testing;
using EndToEnd.Tests;
using Microsoft.Playwright;
using Sim.Core.Cities;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Dashboard.E2E.Tests;

public sealed class ConfiguredCityFixture : IAsyncLifetime
{
    private string? _scenarioPath;
    private AppHostFixture? _host;

    internal int ExpectedHomes { get; private set; }
    internal bool IsFileCity { get; private set; }
    internal AppHostFixture Host => _host ?? throw new InvalidOperationException("City fixture is not initialized.");

    public async ValueTask InitializeAsync()
    {
        _scenarioPath = Path.GetTempFileName();
        string? path = Environment.GetEnvironmentVariable("VPP_DASHBOARD_CITY_PATH");
        object scenario;
        if (string.IsNullOrWhiteSpace(path))
        {
            ExpectedHomes = 6;
            scenario = new
            {
                startUtc = "2024-01-01T00:00:00Z",
                durationSeconds = 7200,
                syntheticCity = new
                {
                    homeCount = ExpectedHomes,
                    circuitCount = 2,
                    transformersPerCircuit = 1,
                    homesPerTransformer = 3
                },
                weather = new { outdoorC = 22 },
            };
        }
        else
        {
            IsFileCity = true;
            string cityPath = Path.GetFullPath(path);
            ExpectedHomes = CityFile.ReadFile(cityPath).HomeCount;
            string sibling = Path.Combine(Path.GetDirectoryName(cityPath)!, "grid.csv");
            scenario = new
            {
                startUtc = "2024-01-01T00:00:00Z",
                durationSeconds = 7200,
                cityPath,
                gridPath = File.Exists(sibling) ? sibling : null,
                weather = new { outdoorC = 22 },
            };
        }

        await File.WriteAllTextAsync(_scenarioPath, JsonSerializer.Serialize(scenario), TestContext.Current.CancellationToken);
        _host = new AppHostFixture();
        await _host.InitializeAsync([$"--SIM_SCENARIO_PATH={_scenarioPath}"]);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_host is not null)
            {
                await _host.DisposeAsync();
            }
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
public sealed class ConfiguredCityCollectionDefinition :
    ICollectionFixture<ConfiguredCityFixture>, ICollectionFixture<BrowserFixture>
{
    public const string Name = "configured-city";
}

[Trait("Category", "Playwright")]
[Collection(ConfiguredCityCollectionDefinition.Name)]
public sealed class ConfiguredCityTests(ConfiguredCityFixture city, BrowserFixture browser)
{
    [Fact]
    public async Task Every_configured_city_home_appears_and_heat_spike_reaches_sim()
    {
        using HttpClient dashboard = city.Host.App.CreateHttpClient("dashboard");
        IPage page = await browser.Browser.NewPageAsync();
        try
        {
            await page.GotoAsync(dashboard.BaseAddress!.ToString());
            await page.Locator("nav[data-interactive=true]").WaitForAsync(new() { Timeout = 60_000 });
            await page.GetByRole(AriaRole.Tab, new() { Name = "Controls", Exact = true }).ClickAsync();
            ILocator heat = page.GetByRole(AriaRole.Button, new() { Name = "Inject heat spike (+8 °C, 1 h)" });
            await heat.ClickAsync(new() { Timeout = 60_000 });
            await Expect(page.Locator("section[aria-label=Controls]")).ToContainTextAsync("heat spike until sim second",
                new() { Timeout = 60_000 });
            await page.WaitForFunctionAsync(
                """
                count => typeof window.__fleetMapPointCountForTest === 'function'
                    && window.__fleetMapPointCountForTest() === count
                    && window.__fleetMapDataCountForTest() === count
                """,
                city.ExpectedHomes, new() { Timeout = 120_000 });
            await Expect(page.Locator("#fleet-map")).ToBeVisibleAsync();
            if (city.IsFileCity)
            {
                // The real city acceptance also crosses a complete five-minute settlement
                // interval and verifies measured net load reaches the map for every home.
                await page.GetByRole(AriaRole.Button, new() { Name = "5x", Exact = true }).ClickAsync();
                await Expect(page.Locator("section[aria-label=Controls]")).ToContainTextAsync("speed 5.0x");
                await page.WaitForFunctionAsync(
                    "count => window.__fleetMapMeasuredCountForTest() === count",
                    city.ExpectedHomes, new() { Timeout = 480_000 });
            }

            if (Environment.GetEnvironmentVariable("VPP_DASHBOARD_SCREENSHOT") is { Length: > 0 } screenshot)
            {
                await page.ScreenshotAsync(new() { Path = screenshot, FullPage = true });
            }

            await page.GetByRole(AriaRole.Tab, new() { Name = "Replay", Exact = true }).ClickAsync();
            await Expect(page.Locator("section[aria-label=Replay]")).ToContainTextAsync("Stored sim seconds",
                new() { Timeout = 60_000 });
            await Expect(page.Locator("section[aria-label=Replay]")).ToContainTextAsync("Stored sim seconds 1 to");
            await page.GetByRole(AriaRole.Button, new() { Name = "Load", Exact = true }).ClickAsync();
            await Expect(page.Locator("section[aria-label=Replay]")).ToContainTextAsync(
                "readings, sim time", new() { Timeout = 120_000 });
            ILocator scrubber = page.Locator("input[type=range]");
            string lastReadingIndex = await scrubber.GetAttributeAsync("max") ?? throw new InvalidOperationException("Replay has no range.");
            await scrubber.PressAsync("End");
            await Expect(scrubber).ToHaveValueAsync(lastReadingIndex);
            await Expect(page.Locator("section[aria-label=Replay]")).ToContainTextAsync("device");
            await Expect(page.Locator("#fleet-map")).ToBeVisibleAsync();
        }
        finally
        {
            await page.CloseAsync();
        }
    }
}
