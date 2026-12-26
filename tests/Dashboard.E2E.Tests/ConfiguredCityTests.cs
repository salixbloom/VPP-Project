using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
    internal bool RequireMeteredMap { get; private set; }
    internal float OutdoorC { get; private set; } = 22;
    internal float SolarIrradiance { get; private set; }
    internal AppHostFixture Host => _host ?? throw new InvalidOperationException("City fixture is not initialized.");

    public async ValueTask InitializeAsync()
    {
        _scenarioPath = Path.GetTempFileName();
        string? path = Environment.GetEnvironmentVariable("VPP_DASHBOARD_CITY_PATH");
        object scenario;
        string? scenarioPath = Environment.GetEnvironmentVariable("VPP_DASHBOARD_SCENARIO_PATH");
        if (!string.IsNullOrWhiteSpace(scenarioPath))
        {
            JsonNode configured = JsonNode.Parse(await File.ReadAllTextAsync(scenarioPath, TestContext.Current.CancellationToken))!;
            ExpectedHomes = configured["syntheticCity"]!["homeCount"]!.GetValue<int>();
            OutdoorC = configured["weather"]!["outdoorC"]!.GetValue<float>();
            SolarIrradiance = configured["weather"]!["irradianceWPerM2"]?.GetValue<float>() ?? 0;
            // Keep the city responsive to interactive controls during browser acceptance.
            configured["speed"] = 1;
            RequireMeteredMap = true;
            scenario = configured;
        }
        else if (string.IsNullOrWhiteSpace(path))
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
            RequireMeteredMap = true;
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
            await Expect(page.Locator("[data-bar=time]")).ToContainTextAsync(new Regex("[AP]M"), new() { Timeout = 60_000 });
            await Expect(page.Locator(".day-chart .band").First).ToBeAttachedAsync(new() { Timeout = 120_000 });
            await page.GetByRole(AriaRole.Tab, new() { Name = "Controls", Exact = true }).ClickAsync();
            ILocator heat = page.GetByRole(AriaRole.Button, new() { Name = "Heat spike: +8 °C, 1 h" });
            await heat.ClickAsync(new() { Timeout = 60_000 });
            await Expect(page.Locator("section[aria-label=Controls]")).ToContainTextAsync("Heat spike until:",
                new() { Timeout = 60_000 });
            await page.WaitForFunctionAsync(
                """
                count => typeof window.__fleetMapPointCountForTest === 'function'
                    && window.__fleetMapPointCountForTest() === count
                    && window.__fleetMapDataCountForTest() === count
                """,
                city.ExpectedHomes, new() { Timeout = 120_000 });
            await Expect(page.Locator("#fleet-map")).ToBeVisibleAsync();
            if (city.RequireMeteredMap)
            {
                // Large-city acceptance also crosses a complete five-minute settlement
                // interval and verifies measured net load reaches the map for every home.
                await page.GetByRole(AriaRole.Button, new() { Name = "5x", Exact = true }).ClickAsync();
                await Expect(page.Locator("section[aria-label=Controls]")).ToContainTextAsync("Speed: 5.0x");
                await page.WaitForFunctionAsync(
                    "count => window.__fleetMapMeasuredCountForTest() === count",
                    city.ExpectedHomes, new() { Timeout = 480_000 });
            }

            // Exercise the controls against actual simulation weather telemetry.
            await page.GetByLabel("Temperature change (°C)").FillAsync("-5");
            await page.GetByLabel("Sunlight (%)").FillAsync("25");
            await page.GetByLabel("Duration (sim minutes)").FillAsync("5");
            await page.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync();
            ILocator controls = page.Locator("section[aria-label=Controls]");
            await Expect(controls).ToContainTextAsync("-5.0 °C · 25% sun", new() { Timeout = 60_000 });
            await Expect(controls).ToContainTextAsync($"{city.OutdoorC - 5:F1} °C");
            await Expect(controls).ToContainTextAsync($"{city.SolarIrradiance * 0.25f:F0} W/m²");
            await page.GetByRole(AriaRole.Button, new() { Name = "Reset weather" }).ClickAsync();
            await Expect(controls).ToContainTextAsync("0.0 °C · 100% sun", new() { Timeout = 60_000 });
            await Expect(controls).ToContainTextAsync($"{city.OutdoorC:F1} °C");

            // A new sky reaches the simulation, the controls, the status bar and the map's ground.
            await page.WaitForFunctionAsync("() => document.getElementById('fleet-map').dataset.sunlight === '1.00'", null, new() { Timeout = 60_000 });
            ILocator clouds = page.GetByRole(AriaRole.Button, new() { Name = "Clouds", Exact = true });
            await Expect(clouds).ToBeDisabledAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Overcast, high" }).ClickAsync();
            await Expect(controls.Locator("[aria-pressed=true]")).ToContainTextAsync("Overcast, high", new() { Timeout = 60_000 });
            await Expect(page.Locator("[data-bar=weather]")).ToContainTextAsync("Overcast, high");
            await page.WaitForFunctionAsync("() => Number(document.getElementById('fleet-map').dataset.sunlight) < 1", null, new() { Timeout = 60_000 });

            // Clouds can be hidden while there are some, which changes the picture and nothing else.
            await Expect(clouds).ToBeEnabledAsync(new() { Timeout = 60_000 });
            await Expect(clouds).ToHaveAttributeAsync("aria-pressed", "true");
            await clouds.ClickAsync();
            await Expect(clouds).ToHaveAttributeAsync("aria-pressed", "false");
            await Expect(page.Locator("[data-bar=weather]")).ToContainTextAsync("Overcast, high");
            await clouds.ClickAsync();
            await Expect(clouds).ToHaveAttributeAsync("aria-pressed", "true");
            await page.GetByRole(AriaRole.Button, new() { Name = "Clear sky" }).ClickAsync();
            // The last clouds take five sim minutes to leave, so hurry them along.
            await page.GetByLabel("Custom speed").FillAsync("30");
            await page.GetByRole(AriaRole.Button, new() { Name = "Set speed", Exact = true }).ClickAsync();
            await Expect(clouds).ToBeDisabledAsync(new() { Timeout = 120_000 });
            await page.GetByRole(AriaRole.Button, new() { Name = "1x", Exact = true }).ClickAsync();
            await Expect(controls).ToContainTextAsync("Speed: 1.0x", new() { Timeout = 60_000 });

            // Select a sector, click a live home point, then select a different
            // home through the linked fleet list.
            ILocator circuit = page.Locator("#fleet-map-circuit");
            string circuitId = await circuit.Locator("option").Nth(1).GetAttributeAsync("value")
                ?? throw new InvalidOperationException("No circuit in live map.");
            await circuit.SelectOptionAsync(circuitId);
            ILocator fleet = page.Locator("section[aria-label=Fleet]");
            await Expect(fleet.GetByRole(AriaRole.Heading, new() { Name = $"Circuit {circuitId}", Exact = true })).ToBeVisibleAsync();
            // Every home draws at least its base load, so the sector must be rippling.
            await page.WaitForFunctionAsync("() => window.__fleetMapRippleCountForTest() > 0", null, new() { Timeout = 60_000 });
            // 300 unevenly scattered homes: however close two are, their rings must not touch.
            Assert.Equal(0, await page.EvaluateAsync<int>("""
                () => window.__fleetMapRingOverlapsForTest(Array.from({ length: 300 },
                    (_, i) => ({ x: (i * 0.618034) % 1, y: (i * i * 0.754878) % 1 })))
                """));
            await Expect(fleet.Locator(".power-mix .slice").First).ToBeAttachedAsync(new() { Timeout = 60_000 });
            ILocator rows = fleet.Locator("tr[data-home-id]");
            await Expect(rows.First).ToBeVisibleAsync(new() { Timeout = 60_000 });
            string firstId = await rows.First.GetAttributeAsync("data-home-id") ?? throw new InvalidOperationException("No first home.");
            float[] coordinates = await page.EvaluateAsync<float[]>(
                "id => { const p = window.__fleetMapScreenPointForTest(id); return [p.x, p.y]; }",
                uint.Parse(firstId, CultureInfo.InvariantCulture));
            await page.Locator("#fleet-map").ClickAsync(new() { Position = new Position { X = coordinates[0], Y = coordinates[1] } });
            await Expect(fleet.Locator("tr.selected-home")).ToHaveAttributeAsync("data-home-id", firstId);
            await Expect(fleet).ToContainTextAsync("Transformer", new() { Timeout = 60_000 });
            ILocator flow = page.Locator(".home-flow");
            await Expect(flow).ToContainTextAsync("Electric panel", new() { Timeout = 60_000 });
            await Expect(flow.Locator(".kind-BaseLoad .dots")).ToHaveCountAsync(1);
            await flow.GetByRole(AriaRole.Button).ClickAsync();
            await Expect(flow).ToHaveCountAsync(0);
            await Expect(page.Locator("#fleet-map")).ToHaveAttributeAsync("data-selected-home", "");
            string secondId = await rows.Nth(1).GetAttributeAsync("data-home-id") ?? throw new InvalidOperationException("No second home.");
            await rows.Nth(1).GetByRole(AriaRole.Button).ClickAsync();
            await Expect(fleet.Locator("tr.selected-home")).ToHaveAttributeAsync("data-home-id", secondId);
            ILocator selection = page.Locator("#fleet-map-selection");
            await Expect(selection).ToContainTextAsync($"Home {secondId}");
            await Expect(page.Locator("#fleet-map")).ToHaveAttributeAsync("data-selected-home", secondId);
            string beforeZoom = await selection.InnerTextAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Zoom in", Exact = true }).ClickAsync();
            await Expect(selection).Not.ToHaveTextAsync(beforeZoom);
            await page.GetByRole(AriaRole.Button, new() { Name = "Zoom out", Exact = true }).ClickAsync();
            await Expect(selection).ToHaveTextAsync(beforeZoom);

            if (Environment.GetEnvironmentVariable("VPP_DASHBOARD_SCREENSHOT") is { Length: > 0 } screenshot)
            {
                await page.ScreenshotAsync(new() { Path = screenshot, FullPage = true });
            }

            await page.GetByRole(AriaRole.Button, new() { Name = "Reset map", Exact = true }).ClickAsync();
            await Expect(selection).ToContainTextAsync("City overview");
            // These homes are on the invented grid, so no real ground is drawn under them.
            await Expect(page.Locator("#fleet-map-ground")).ToBeHiddenAsync();
            await page.GetByRole(AriaRole.Tab, new() { Name = "Replay", Exact = true }).ClickAsync();
            await Expect(page.Locator("section[aria-label=Replay]")).ToContainTextAsync("Stored sim seconds",
                new() { Timeout = 60_000 });
            await Expect(page.Locator("section[aria-label=Replay]")).ToContainTextAsync("Stored sim seconds: 1–");
            await page.GetByRole(AriaRole.Button, new() { Name = "Load", Exact = true }).ClickAsync();
            await Expect(page.Locator("section[aria-label=Replay]")).ToContainTextAsync(
                "Readings in range:", new() { Timeout = 120_000 });
            ILocator scrubber = page.Locator("input[type=range]");
            string lastReadingIndex = await scrubber.GetAttributeAsync("max") ?? throw new InvalidOperationException("Replay has no range.");
            await scrubber.PressAsync("End");
            await Expect(scrubber).ToHaveValueAsync(lastReadingIndex);
            await Expect(page.Locator("section[aria-label=Replay]")).ToContainTextAsync("Device:");
            await Expect(page.Locator("#fleet-map")).ToBeVisibleAsync();
        }
        finally
        {
            await page.CloseAsync();
        }
    }
}
