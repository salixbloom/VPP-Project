using System.Net.Http.Json;
using Aspire.Hosting.Testing;
using EndToEnd.Tests;
using Microsoft.AspNetCore.SignalR.Client;
using Shouldly;
using Xunit;

namespace Dashboard.E2E.Tests;

/// <summary>
/// Its own isolated Aspire instance, separate from every other collection in this project: a
/// throughput comparison needs a quiet baseline, which a shared, concurrently-used instance
/// (<c>EndToEnd.Tests</c>'s own collection, or <see cref="ReplayAndControlsTests"/>'s, which
/// pauses the sim) cannot offer.
/// </summary>
[CollectionDefinition(Name)]
public sealed class DashboardLoadCollectionDefinition : ICollectionFixture<AppHostFixture>
{
    public const string Name = "dashboard-load";
}

/// <summary>
/// <c>PLAN-phase2.md</c> 4's "<c>Load</c>: several open dashboards don't slow ingest or dispatch" -
/// a real, comparative throughput measurement against the real pipeline, not a hard-coded latency
/// bound. <c>MapBroadcastService</c>'s own design (decision 0069) is one poller serving every
/// connected client via <c>Clients.All</c>, not one poll per client, which is what this test
/// actually checks held under real concurrent SignalR connections.
/// <para>
/// Measured as a before/after comparison within one test run - genuinely real wall-clock time, but
/// used as a throughput measurement (the same category `AGENTS.md` already accepts for
/// BenchmarkDotNet's `Performance` tests), not as a correctness proof standing in for sim logic.
/// </para>
/// </summary>
[Trait("Category", "Load")]
[Collection(DashboardLoadCollectionDefinition.Name)]
public sealed class DashboardLoadTests
{
    private const int OpenDashboards = 5;

    /// <summary>
    /// Long enough to average out single-batch jitter (the stub publishes every 2 s, so this
    /// spans roughly 10 of them) without making the test slow.
    /// </summary>
    private static readonly TimeSpan MeasurementWindow = TimeSpan.FromSeconds(20);

    private readonly AppHostFixture _app;

    public DashboardLoadTests(AppHostFixture app) => _app = app;

    [Fact]
    public async Task Several_open_dashboards_do_not_meaningfully_slow_ingest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient ingest = _app.App.CreateHttpClient("vpp-ingest");
        using HttpClient dashboard = _app.App.CreateHttpClient("dashboard");

        long baselineDelta = await MeasureBatchDeltaAsync(ingest, ct);
        baselineDelta.ShouldBeGreaterThan(0, "the baseline must include real ingest traffic");

        List<HubConnection> connections = [];
        try
        {
            string hubUrl = new Uri(dashboard.BaseAddress!, "/hubs/dashboard").ToString();
            for (int i = 0; i < OpenDashboards; i++)
            {
                HubConnection connection = new HubConnectionBuilder().WithUrl(hubUrl).Build();
                await connection.StartAsync(ct);
                connections.Add(connection);
            }

            long loadedDelta = await MeasureBatchDeltaAsync(ingest, ct);

            // Generous on purpose - the claim is "does not meaningfully slow", not "zero
            // measurable difference" on a shared test runner. A real regression (polling per
            // client instead of broadcasting once, say) would show far more than a 30% drop.
            long floor = (long)(baselineDelta * 0.7);
            loadedDelta.ShouldBeGreaterThanOrEqualTo(floor,
                $"ingest received only {loadedDelta} batches in {MeasurementWindow.TotalSeconds}s " +
                $"with {OpenDashboards} dashboards open, vs {baselineDelta} without - that is a " +
                "meaningful slowdown, not noise");
        }
        finally
        {
            foreach (HubConnection connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    private static async Task<long> MeasureBatchDeltaAsync(HttpClient ingest, CancellationToken ct)
    {
        long before = await ReadBatchesAsync(ingest, ct);
        await Task.Delay(MeasurementWindow, ct);
        long after = await ReadBatchesAsync(ingest, ct);
        return after - before;
    }

    private static async Task<long> ReadBatchesAsync(HttpClient ingest, CancellationToken ct)
    {
        IngestStats? stats = await ingest.GetFromJsonAsync<IngestStats>("/stats", ct);
        return stats?.Batches ?? 0;
    }

    private sealed record IngestStats(long Batches);
}
