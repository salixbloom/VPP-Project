using System.Net.Http.Json;
using System.Text.Json;

namespace Dashboard.Services;

/// <summary>
/// Reads the three backends' own HTTP endpoints - the dashboard is an operator view over
/// <c>Contracts</c>-adjacent HTTP responses, not another subscriber on the MQTT bus (decision
/// 0069). Every call tolerates the backend being briefly unreachable (a service still starting,
/// a transient network blip) by returning an empty/default result rather than throwing - a
/// dashboard that crashed because one poll failed would be worse than one that shows stale data
/// for a tick.
/// </summary>
internal sealed class BackendClient(IHttpClientFactory httpClientFactory)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public Task<IReadOnlyList<DeviceSnapshotDto>> GetFleetAsync(CancellationToken ct) =>
        GetAsync<IReadOnlyList<DeviceSnapshotDto>>("vpp-ingest", "/fleet", [], ct);

    public Task<HomeMapResponseDto?> GetHomeMapAsync(CancellationToken ct) =>
        GetAsync<HomeMapResponseDto?>("vpp-ingest", "/home-map", null, ct);

    public Task<HomeMapResponseDto?> GetCircuitHomesAsync(uint circuitId, CancellationToken ct) =>
        GetAsync<HomeMapResponseDto?>("vpp-ingest", $"/home-map?circuitId={circuitId}", null, ct);

    public Task<HomeDetailDto?> GetHomeAsync(uint homeId, CancellationToken ct) =>
        GetAsync<HomeDetailDto?>("vpp-ingest", $"/homes/{homeId}", null, ct);

    public Task<PowerMixDto?> GetPowerMixAsync(uint? circuitId, CancellationToken ct) =>
        GetAsync<PowerMixDto?>("vpp-ingest", circuitId is { } id ? $"/power-mix?circuitId={id}" : "/power-mix", null, ct);

    public Task<IReadOnlyList<EligibilityResultDto>> GetEligibilityAsync(CancellationToken ct) =>
        GetAsync<IReadOnlyList<EligibilityResultDto>>("vpp-ingest", "/eligibility", [], ct);

    public Task<IReadOnlyList<PoolDto>> GetPoolsAsync(CancellationToken ct) =>
        GetAsync<IReadOnlyList<PoolDto>>("vpp-ingest", "/pools", [], ct);

    public Task<UtilityFleetDto?> GetUtilityFleetAsync(CancellationToken ct) =>
        GetAsync<UtilityFleetDto?>("vpp-ingest", "/market/utility-candidates", null, ct);

    public Task<LiveEventFeedDto?> GetEventsAsync(CancellationToken ct) =>
        GetAsync<LiveEventFeedDto?>("vpp-ingest", "/events", null, ct);

    public Task<LiveForecastDto?> GetForecastAsync(CancellationToken ct) =>
        GetAsync<LiveForecastDto?>("vpp-ingest", "/forecast", null, ct);

    public Task<CapacitySettlementStatusDto?> GetSettlementStatusAsync(CancellationToken ct) =>
        GetAsync<CapacitySettlementStatusDto?>("market-sim", "/settlement/status", null, ct);

    public Task<IngestStatsDto?> GetIngestStatsAsync(CancellationToken ct) =>
        GetAsync<IngestStatsDto?>("vpp-ingest", "/stats", null, ct);

    public Task<PublishStatsDto?> GetPublishStatsAsync(CancellationToken ct) =>
        GetAsync<PublishStatsDto?>("sim-host", "/published", null, ct);

    public Task<PublishLagDto?> GetPublishLagAsync(CancellationToken ct) =>
        GetAsync<PublishLagDto?>("sim-host", "/publish-lag", null, ct);

    public Task<SimControlStatusDto?> GetSimControlAsync(CancellationToken ct) =>
        GetAsync<SimControlStatusDto?>("sim-host", "/control", null, ct);

    public Task<IReadOnlyList<LedgerEntryDto>> GetLedgerAsync(long fromSimTimeSeconds, long toSimTimeSeconds, CancellationToken ct) =>
        GetAsync<IReadOnlyList<LedgerEntryDto>>(
            "market-sim", $"/ledger?from={fromSimTimeSeconds}&to={toSimTimeSeconds}", [], ct);

    public Task<HistoryRangeDto?> GetHistoryRangeAsync(CancellationToken ct) =>
        GetAsync<HistoryRangeDto?>("vpp-ingest", "/history/range", null, ct);

    public Task<IReadOnlyList<HistoricalReadingDto>?> GetHistoryAsync(long fromSimTimeSeconds, long toSimTimeSeconds, CancellationToken ct) =>
        GetAsync<IReadOnlyList<HistoricalReadingDto>?>(
            "vpp-ingest", $"/history?from={fromSimTimeSeconds}&to={toSimTimeSeconds}", null, ct);

    public Task<bool> PostControlAsync(string path, CancellationToken ct) =>
        PostAsync("sim-host", path, ct);

    private async Task<T> GetAsync<T>(string clientName, string path, T fallback, CancellationToken ct)
    {
        try
        {
            using HttpClient client = httpClientFactory.CreateClient(clientName);
            T? result = await client.GetFromJsonAsync<T>(path, JsonOptions, ct).ConfigureAwait(false);
            return result ?? fallback;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException)
        {
            return fallback;
        }
    }

    private async Task<bool> PostAsync(string clientName, string path, CancellationToken ct)
    {
        try
        {
            using HttpClient client = httpClientFactory.CreateClient(clientName);
            using HttpResponseMessage response = await client
                .PostAsync(new Uri(path, UriKind.Relative), content: null, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}
