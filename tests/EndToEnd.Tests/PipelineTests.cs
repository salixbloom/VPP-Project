using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Aspire.Hosting.Testing;
using Shouldly;
using Xunit;

namespace EndToEnd.Tests;

/// <summary>
/// <c>PLAN.md</c> 0.6's end-to-end assertions, against the real orchestrated system: Mosquitto and
/// TimescaleDB in containers, the four services as processes.
/// <para>
/// Everything is observed over HTTP because each service runs in its own process - the test cannot
/// reach into their objects, which is exactly why <c>Sim.Host</c> exposes <c>/published</c> and
/// <c>Vpp.Ingest</c> exposes <c>/stats</c>.
/// </para>
/// </summary>
[Trait("Category", "EndToEnd")]
[Collection(AppHostCollectionDefinition.Name)]
public sealed class PipelineTests
{
    /// <summary>
    /// How long to wait for a batch to make it through. The stub publishes every 2 s, so this
    /// allows for several intervals plus the subscriber's connect retry.
    /// </summary>
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(90);

    private readonly AppHostFixture _fixture;

    public PipelineTests(AppHostFixture fixture) => _fixture = fixture;

    /// <summary>
    /// Polls until <paramref name="predicate"/> holds, then returns that snapshot. Polling rather
    /// than a single read because the pipeline is asynchronous: a one-shot check would be a race,
    /// and sleeping a fixed interval would be slower and still racy.
    /// </summary>
    private static async Task<T> PollAsync<T>(
        Func<Task<T?>> read, Func<T, bool> predicate, string what, CancellationToken ct)
        where T : class
    {
        using CancellationTokenSource timeout =
            CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DeliveryTimeout);

        T? last = null;
        try
        {
            while (true)
            {
                last = await read();
                if (last is not null && predicate(last))
                {
                    return last;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {DeliveryTimeout.TotalSeconds:F0}s waiting for {what}. " +
                $"Last observed: {last?.ToString() ?? "nothing"}.");
        }
    }

    private HttpClient Client(string service) => _fixture.App.CreateHttpClient(service);

    [Theory]
    [InlineData("sim-host", "http/GET /control")]
    [InlineData("vpp-ingest", "database/3 insert readings")]
    [InlineData("market-sim", "http/GET /settlement/status")]
    [InlineData("dashboard", "map/1 fetch homes")]
    public async Task Every_service_reports_how_long_its_own_stages_take(string service, string stage)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = Client(service);
        Profile profile = await PollAsync(() => client.GetFromJsonAsync<Profile>("/profile", ct),
            snapshot => snapshot.Stages.ContainsKey(stage), $"{service} to time '{stage}'", ct);
        profile.Stages[stage].Count.ShouldBeGreaterThan(0);
        profile.CpuSeconds.ShouldBeGreaterThan(0);
    }

    private sealed record Profile(double CpuSeconds, IReadOnlyDictionary<string, ProfileStage> Stages);
    private sealed record ProfileStage(long Count);

    [Fact]
    public async Task Every_service_reports_healthy()
    {
        // The fixture already waited for health, so this would pass vacuously on its own. What it
        // adds is that the endpoint actually serves "Healthy" over HTTP - the fixture's wait uses
        // Aspire's resource notifications, which is a different mechanism.
        foreach (string service in AppHostFixture.ServiceNames)
        {
            using HttpClient client = Client(service);

            using HttpResponseMessage response =
                await client.GetAsync(
                    new Uri("/health", UriKind.Relative), TestContext.Current.CancellationToken);

            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{service} /health");

            string body = await response.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken);
            body.ShouldBe("Healthy", $"{service} /health body");
        }
    }

    /// <summary>
    /// <c>PLAN.md</c> 0.6: "assert that a batch published by the sim is received by ingest."
    /// </summary>
    [Fact]
    public async Task A_batch_published_by_the_sim_reaches_ingest()
    {
        using HttpClient ingest = Client("vpp-ingest");

        IngestStats stats = await PollAsync(
            () => ingest.GetFromJsonAsync<IngestStats>(
                "/stats", TestContext.Current.CancellationToken),
            s => s.Batches > 0,
            "ingest to receive a batch",
            TestContext.Current.CancellationToken);

        stats.Batches.ShouldBeGreaterThan(0);

        // Readings too: a batch that arrived empty would satisfy the count while proving the
        // payload never survived the hop.
        stats.Readings.ShouldBeGreaterThan(0);

        stats.Circuits.ShouldNotBeEmpty();
        CircuitStats circuit = stats.Circuits[0];
        circuit.CircuitId.ShouldBe(1u, "the stub publishes circuit 1");
        circuit.LastSequence.ShouldBeGreaterThan(0ul);

        // The stub starts sim time at zero and advances it per batch, so a positive value means
        // the message carried the simulated clock rather than a default-initialised field.
        circuit.LastSimTimeSeconds.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// <c>PLAN.md</c> 0.6: "a trace spans sim publish → ingest receive."
    /// <para>
    /// Checked by comparing the ids each side reports: ingest's receive span must sit in the same
    /// trace as the sim's publish span, with the publish span as its parent. MQTT carries no trace
    /// context on its own, so this fails outright if the propagation in
    /// <c>TraceContextCarrier</c> is removed.
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_trace_spans_sim_publish_to_ingest_receive()
    {
        using HttpClient ingest = Client("vpp-ingest");
        using HttpClient sim = Client("sim-host");

        IngestStats stats = await PollAsync(
            () => ingest.GetFromJsonAsync<IngestStats>(
                "/stats", TestContext.Current.CancellationToken),
            s => s.LastTraceId is not null && s.LastParentSpanId is not null,
            "ingest to receive a batch carrying trace context",
            TestContext.Current.CancellationToken);

        stats.LastTraceId.ShouldNotBeNullOrWhiteSpace();
        stats.LastParentSpanId.ShouldNotBeNullOrWhiteSpace(
            "a null parent span means the receive started its own trace - propagation is broken");

        // All-zero ids are what an invalid or absent context decodes to, and they would otherwise
        // satisfy the non-null assertions above.
        stats.LastTraceId.ShouldNotBe(new string('0', 32));
        stats.LastParentSpanId.ShouldNotBe(new string('0', 16));

        PublishStats published = await PollAsync(
            () => sim.GetFromJsonAsync<PublishStats>(
                "/published", TestContext.Current.CancellationToken),
            p => p.LastTraceId is not null,
            "the sim to report a published trace",
            TestContext.Current.CancellationToken);

        published.LastTraceId.ShouldNotBeNullOrWhiteSpace();

        // The two sides are read at different moments, so the ids may belong to different batches.
        // Waiting for one batch where they agree is the honest check: a single read could compare
        // batch N against batch N+1 and fail while propagation works perfectly.
        bool linked = await Converged(ingest, sim, TestContext.Current.CancellationToken);

        linked.ShouldBeTrue(
            "ingest's trace id and parent span id must match a batch the sim reported publishing");
    }

    private static async Task<bool> Converged(
        HttpClient ingest, HttpClient sim, CancellationToken ct)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DeliveryTimeout);

        try
        {
            while (true)
            {
                // The sim first: if its snapshot is older than ingest's, the ids cannot match even
                // when everything works. Reading the publisher first makes a match possible.
                PublishStats? published = await sim.GetFromJsonAsync<PublishStats>("/published", ct);
                IngestStats? stats = await ingest.GetFromJsonAsync<IngestStats>("/stats", ct);

                if (published?.LastTraceId is not null
                    && stats?.LastTraceId is not null
                    && string.Equals(published.LastTraceId, stats.LastTraceId, StringComparison.Ordinal)
                    && string.Equals(published.LastSpanId, stats.LastParentSpanId, StringComparison.Ordinal))
                {
                    return true;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Mirrors <c>Vpp.Ingest</c>'s snapshot; its own type is internal.</summary>
    private sealed record IngestStats(
        [property: JsonPropertyName("batches")] long Batches,
        [property: JsonPropertyName("readings")] long Readings,
        [property: JsonPropertyName("lastTraceId")] string? LastTraceId,
        [property: JsonPropertyName("lastParentSpanId")] string? LastParentSpanId,
        [property: JsonPropertyName("circuits")] IReadOnlyList<CircuitStats> Circuits);

    private sealed record CircuitStats(
        [property: JsonPropertyName("circuitId")] uint CircuitId,
        [property: JsonPropertyName("batches")] long Batches,
        [property: JsonPropertyName("lastSequence")] ulong LastSequence,
        [property: JsonPropertyName("lastSimTimeSeconds")] long LastSimTimeSeconds);

    /// <summary>Mirrors <c>Sim.Host</c>'s snapshot; its own type is internal.</summary>
    private sealed record PublishStats(
        [property: JsonPropertyName("batches")] long Batches,
        [property: JsonPropertyName("lastSequence")] ulong LastSequence,
        [property: JsonPropertyName("lastTraceId")] string? LastTraceId,
        [property: JsonPropertyName("lastSpanId")] string? LastSpanId);
}
