using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Testing;
using EndToEnd.Tests;
using Microsoft.Playwright;
using Shouldly;
using Xunit;

namespace Dashboard.E2E.Tests;

public sealed class DispatchLoadFixture : IAsyncLifetime
{
    private string? _scenarioPath;
    internal AppHostFixture Host { get; } = new();

    public async ValueTask InitializeAsync()
    {
        string source = Path.Combine(RepositoryLocator.Root, "scenarios", "dashboard-test-1k.json");
        JsonNode scenario = JsonNode.Parse(await File.ReadAllTextAsync(source, TestContext.Current.CancellationToken))!;
        scenario["durationSeconds"] = 3600;
        scenario["speed"] = 5;
        _scenarioPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(_scenarioPath, scenario.ToJsonString(), TestContext.Current.CancellationToken);
        await Host.InitializeAsync([$"--SIM_SCENARIO_PATH={_scenarioPath}", "--RULES_PROFILE=RtoBaaja2108"]);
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
public sealed class DispatchLoadCollectionDefinition : ICollectionFixture<DispatchLoadFixture>, ICollectionFixture<BrowserFixture>
{
    public const string Name = "dashboard-dispatch-load";
}

[Trait("Category", "Load")]
[Collection(DispatchLoadCollectionDefinition.Name)]
public sealed class DispatchLoadTests(DispatchLoadFixture fixture, BrowserFixture browser)
{
    private const uint Duration = 15;

    /// <summary>Back-to-back bursts per round. One burst lasts about 10 ms, so one pause decides it.</summary>
    private const int SustainedBursts = 10;

    [Fact]
    public async Task Five_live_dashboards_preserve_ingest_and_acknowledged_dispatch_throughput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient ingest = fixture.Host.App.CreateHttpClient("vpp-ingest");
        using HttpClient dashboard = fixture.Host.App.CreateHttpClient("dashboard");
        await WaitForTimeAsync(ingest, 120, ct);
        // First-use compilation would otherwise slow only the baseline and flatter the comparison.
        await SendRepeatedlyAsync(ingest, await ReadTimeAsync(ingest, ct) + 20, ct);
        await WaitForTimeAsync(ingest, await ReadTimeAsync(ingest, ct) + 20 + Duration, ct);
        Throughput baseline = await MeasureAsync(ingest, ct);
        List<IPage> pages = [];
        try
        {
            foreach (string tab in (string[])["Overview", "Events", "Forecast", "Money", "Health"])
            {
                IPage page = await browser.Browser.NewPageAsync();
                pages.Add(page);
                await page.GotoAsync(dashboard.BaseAddress!.ToString());
                await page.Locator("nav[data-interactive=true]").WaitForAsync(new() { Timeout = 120_000 });
                await page.GetByRole(AriaRole.Tab, new() { Name = tab, Exact = true }).ClickAsync();
                await page.WaitForFunctionAsync(
                    "() => typeof window.__fleetMapPointCountForTest === 'function' && window.__fleetMapPointCountForTest() === 1000",
                    null, new() { Timeout = 120_000 });
            }

            Throughput loaded = await MeasureAsync(ingest, ct);
            if (Environment.GetEnvironmentVariable("VPP_PHASE4_LOAD_RESULT") is { Length: > 0 } path)
            {
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { baseline, loaded }), ct);
            }

            TestContext.Current.SendDiagnosticMessage(
                $"Acknowledged commands/s: baseline {baseline.Commands:F1}, five dashboards {loaded.Commands:F1}; "
                + $"published commands/s: baseline {baseline.Published:F1}, five dashboards {loaded.Published:F1}; "
                + $"ingest batches/s: baseline {baseline.Batches:F1}, five dashboards {loaded.Batches:F1}");
            loaded.Published.ShouldBeGreaterThanOrEqualTo(baseline.Published * 0.7,
                "the published-command throughput with five dashboards must retain at least 70% of the baseline");
            loaded.Commands.ShouldBeGreaterThanOrEqualTo(baseline.Commands * 0.7,
                "the median acknowledged-command throughput with five actual dashboards must retain at least 70% of the baseline");
            loaded.Batches.ShouldBeGreaterThanOrEqualTo(baseline.Batches * 0.7,
                "ingest throughput with five actual dashboards must retain at least 70% of the baseline");
        }
        finally
        {
            foreach (IPage page in pages)
            {
                await page.CloseAsync();
            }
        }
    }

    private static async Task<Throughput> MeasureAsync(HttpClient ingest, CancellationToken ct)
    {
        long before = (await ingest.GetFromJsonAsync<Stats>("/stats", ct))!.Batches;
        long measurementStart = Stopwatch.GetTimestamp();
        double[] rates = new double[5];
        int sent = 0;
        TimeSpan sending = TimeSpan.Zero;
        for (int i = 0; i < rates.Length; i++)
        {
            long now = await ReadTimeAsync(ingest, ct);
            long start = now + 20;
            long stamp = Stopwatch.GetTimestamp();
            // A burst spans both independent circuits and more than a hundred real commands. This
            // amortizes HTTP and scheduler jitter that dominates a few-millisecond sample.
            ulong[] ids = await SendBurstAsync(ingest, start, ct);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(100));
            do
            {
                using HttpResponseMessage ackResponse = await ingest.PostAsJsonAsync("/dispatch/acknowledgements", ids, deadline.Token);
                Acknowledgement[] acks = (await ackResponse.Content.ReadFromJsonAsync<Acknowledgement[]>(deadline.Token))!;
                if (acks.Length == ids.Length)
                {
                    acks.Sum(ack => Math.Abs(ack.Ack.AcceptedKw)).ShouldBeGreaterThanOrEqualTo(590f);
                    rates[i] = ids.Length / Stopwatch.GetElapsedTime(stamp).TotalSeconds;
                    break;
                }
            }
            while (await timer.WaitForNextTickAsync(deadline.Token));

            rates[i].ShouldBeGreaterThan(0);

            // The publication rate is all commands over all sending time in every round, so one short
            // pause cannot decide it. These calls follow the acknowledged one instead of overlapping it.
            (int commands, TimeSpan elapsed) = await SendRepeatedlyAsync(ingest, start + Duration, ct);
            sent += commands;
            sending += elapsed;
            await WaitForTimeAsync(ingest, start + (2 * Duration), ct);
        }

        Array.Sort(rates);
        long after = (await ingest.GetFromJsonAsync<Stats>("/stats", ct))!.Batches;
        double batches = (after - before) / Stopwatch.GetElapsedTime(measurementStart).TotalSeconds;
        batches.ShouldBeGreaterThan(0);
        return new(rates[rates.Length / 2], sent / sending.TotalSeconds, batches);
    }

    private static async Task<(int Commands, TimeSpan Elapsed)> SendRepeatedlyAsync(HttpClient ingest, long start, CancellationToken ct)
    {
        int commands = 0;
        long stamp = Stopwatch.GetTimestamp();
        for (int i = 0; i < SustainedBursts; i++)
        {
            commands += (await SendBurstAsync(ingest, start, ct)).Length;
        }

        return (commands, Stopwatch.GetElapsedTime(stamp));
    }

    private static async Task<ulong[]> SendBurstAsync(HttpClient ingest, long start, CancellationToken ct)
    {
        DispatchResponse[] results = await Task.WhenAll(
            PublishAsync(ingest, 1, start, Duration, ct),
            PublishAsync(ingest, 2, start, Duration, ct));
        results.ShouldAllBe(result => result.Attempted && result.AchievedKw >= 299f);
        ulong[] ids = [.. results.SelectMany(result => result.Outcomes)
            .Where(outcome => outcome.CommandId.HasValue).Select(outcome => outcome.CommandId!.Value)];
        ids.Length.ShouldBeGreaterThanOrEqualTo(120);
        return ids;
    }

    private static async Task<DispatchResponse> PublishAsync(HttpClient ingest, uint circuitId,
        long start, uint duration, CancellationToken ct)
    {
        using HttpResponseMessage response = await ingest.PostAsJsonAsync($"/dispatch/pool/{circuitId}",
            new { TargetKw = 300f, StartTimeSeconds = start, DurationSeconds = duration }, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<DispatchResponse>(ct))!;
    }

    private static async Task WaitForTimeAsync(HttpClient ingest, long target, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250));
        do
        {
            if (await ReadTimeAsync(ingest, deadline.Token) >= target)
            {
                return;
            }
        }
        while (await timer.WaitForNextTickAsync(deadline.Token));
    }

    private static async Task<long> ReadTimeAsync(HttpClient ingest, CancellationToken ct) =>
        (await ingest.GetFromJsonAsync<Stats>("/stats", ct))!.Circuits.Select(circuit => circuit.LastSimTimeSeconds).DefaultIfEmpty().Max();

    private sealed record Throughput(double Commands, double Published, double Batches);
    private sealed record Stats(long Batches, IReadOnlyList<CircuitStatus> Circuits);
    private sealed record CircuitStatus(long LastSimTimeSeconds);
    private sealed record DispatchResponse(bool Attempted, float AchievedKw, Outcome[] Outcomes);
    private sealed record Outcome(ulong? CommandId);
    private sealed record Acknowledgement(ulong CommandId, AckResult Ack);
    private sealed record AckResult(float AcceptedKw);
}
