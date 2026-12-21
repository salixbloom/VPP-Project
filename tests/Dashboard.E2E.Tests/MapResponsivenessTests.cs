using Microsoft.Playwright;
using Shouldly;
using Xunit;

namespace Dashboard.E2E.Tests;

/// <summary>
/// Shares one standalone <c>Dashboard</c> process and one headless Chromium instance across the
/// map-responsiveness tests. Neither depends on the other, so one collection with two fixtures
/// (rather than two collections) is the right granularity here - no Aspire stack, no risk of
/// interfering with the isolated-Aspire collections used elsewhere in this project.
/// </summary>
[CollectionDefinition(Name)]
public sealed class StandaloneDashboardCollectionDefinition :
    ICollectionFixture<StandaloneDashboardFixture>, ICollectionFixture<BrowserFixture>
{
    public const string Name = "standalone-dashboard";
}

/// <summary>
/// <c>PLAN-phase2.md</c> 4's "Playwright: the map renders 100,000 homes and stays responsive with
/// live updates" - against a real WebGL2 canvas in a real browser. Rather than standing up a
/// 100,000-home Aspire-orchestrated city (Phase 5's own "scale runs" concern, not Phase 4's), the
/// map's own test hooks (<c>window.__fleetMapRenderForTest</c>/<c>__fleetMapPointCountForTest</c>,
/// <c>wwwroot/map.js</c>) are used to feed the renderer a snapshot of that shape directly - this
/// is a genuine test of the thing Phase 4 is actually responsible for (the map mechanism), not a
/// restatement of whether the backend can produce that many homes yet.
/// </summary>
[Trait("Category", "Playwright")]
[Collection(StandaloneDashboardCollectionDefinition.Name)]
public sealed class MapResponsivenessTests
{
    private const int PointCount = 100_000;

    private readonly StandaloneDashboardFixture _dashboard;
    private readonly BrowserFixture _browser;

    public MapResponsivenessTests(StandaloneDashboardFixture dashboard, BrowserFixture browser)
    {
        _dashboard = dashboard;
        _browser = browser;
    }

    [Fact]
    public async Task Map_renders_100000_points_and_stays_responsive()
    {
        IPage page = await _browser.Browser.NewPageAsync();
        try
        {
            await page.GotoAsync(_dashboard.BaseAddress.ToString());
            await page.Locator("#fleet-map").WaitForAsync();

            // The canvas element exists in the server-rendered markup immediately, but map.js is
            // only imported once Blazor Server's circuit finishes connecting and MapView.razor's
            // OnAfterRenderAsync runs its JS interop - which is asynchronous and not reflected by
            // the DOM at all, hence waiting on the function it installs rather than the element.
            await page.WaitForFunctionAsync("() => typeof window.__fleetMapReadyForTest === 'function' && window.__fleetMapReadyForTest()");

            // The snapshot is built INSIDE the page from a single integer argument, not passed in
            // from C# as 100,000 points of structured data: passing that much data as one
            // Playwright argument (whether a structured object or one big JSON string) produced
            // an empty array on the JS side often enough - sometimes, not always, so a sheer size
            // or chunking boundary rather than a hard limit - to make this the far more reliable
            // shape for a scale test whose actual point is the renderer, not the data transfer.
            double[] measurement = await page.EvaluateAsync<double[]>(
                """
                (pointCount) => {
                    const points = [];
                    for (let i = 0; i < pointCount; i++) {
                        points.push({
                            deviceId: i,
                            circuitId: i % 200,
                            x: (i % 316) / 316,
                            y: Math.floor(i / 316) / 316,
                            netLoadKw: (i % 7) - 3,
                            circuitConstrained: i % 97 === 0,
                            eligible: i % 11 !== 0,
                        });
                    }

                    const snapshot = { simTimeSeconds: 0, points };
                    const start = performance.now();
                    window.__fleetMapRenderForTest(snapshot);
                    return [performance.now() - start, window.__fleetMapPointCountForTest()];
                }
                """,
                PointCount);

            // A real empty hub broadcast can arrive between two separate Evaluate calls.
            // Measure the point count in the same JS task as the rendering.
            measurement[1].ShouldBe(PointCount);

            // Generous on purpose: the claim is "stays responsive", not a specific frame budget.
            // A real stall (a hung renderer, an accidental O(n^2) path) would show up as seconds,
            // not milliseconds.
            measurement[0].ShouldBeLessThan(1000,
                $"rendering {PointCount} points took {measurement[0]}ms - the map must stay responsive at this scale");
        }
        finally
        {
            await page.CloseAsync();
        }
    }
}
