using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using ServiceDefaults;

namespace Dashboard.Services;

/// <summary>Records sampled operator projections once per five simulated minutes, irrespective of open browsers.</summary>
internal sealed partial class ReplayRecorder(BackendClient backend, MapBroadcastService map,
    ReplayFrameStore store, ILogger<ReplayRecorder> logger) : BackgroundService
{
    private const int IntervalSeconds = 300;
    private long _lastTime = -IntervalSeconds;
    private IngestStatsDto? _lastIngest;
    private long _lastTimestamp;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        do
        {
            try
            {
                MapSnapshot snapshot = map.Latest;
                if (snapshot.Points.Count != 0 && snapshot.SimTimeSeconds >= _lastTime + IntervalSeconds)
                {
                    await CaptureAsync(snapshot, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested
                && ex is NpgsqlException or HttpRequestException or System.Text.Json.JsonException)
            {
                LogRetry(ex.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private static readonly Stage CaptureStage = StageTimings.Stage("replay/record a frame");

    private async Task CaptureAsync(MapSnapshot snapshot, CancellationToken ct)
    {
        using StageScope capturing = CaptureStage.Measure();
        Task<IReadOnlyList<DeviceSnapshotDto>> devices = backend.GetFleetAsync(ct);
        Task<LiveEventFeedDto?> events = backend.GetEventsAsync(ct);
        Task<LiveForecastDto?> forecast = backend.GetForecastAsync(ct);
        Task<CapacitySettlementStatusDto?> settlement = backend.GetSettlementStatusAsync(ct);
        Task<IngestStatsDto?> ingest = backend.GetIngestStatsAsync(ct);
        Task<PublishStatsDto?> published = backend.GetPublishStatsAsync(ct);
        Task<PublishLagDto?> lag = backend.GetPublishLagAsync(ct);
        Task<SimControlStatusDto?> controls = backend.GetSimControlAsync(ct);
        Task<UtilityFleetDto?> utility = backend.GetUtilityFleetAsync(ct);
        UtilityFleetDto? utilityFleet = await utility.ConfigureAwait(false);
        Task<IReadOnlyList<PoolDto>> pools = utilityFleet is null
            ? backend.GetPoolsAsync(ct) : Task.FromResult<IReadOnlyList<PoolDto>>([]);
        Task<IReadOnlyList<EligibilityResultDto>> eligibility = utilityFleet is null
            ? backend.GetEligibilityAsync(ct) : Task.FromResult<IReadOnlyList<EligibilityResultDto>>([]);
        await Task.WhenAll(devices, pools, eligibility, events, forecast, settlement, ingest, published, lag, controls)
            .ConfigureAwait(false);

        IReadOnlyList<DeviceSnapshotDto> deviceRows = await devices.ConfigureAwait(false);
        IReadOnlyList<EligibilityResultDto> eligibilityRows = await eligibility.ConfigureAwait(false);
        if (await events.ConfigureAwait(false) is not { } eventFeed || await forecast.ConfigureAwait(false) is not { } forecastFeed
            || await settlement.ConfigureAwait(false) is not { } settlementStatus || await ingest.ConfigureAwait(false) is not { } stats
            || deviceRows.Count == 0
            || (eventFeed.Profile == "SpokaneToday" ? utilityFleet is null : eligibilityRows.Count == 0))
        {
            return;
        }

        long now = Math.Max(snapshot.SimTimeSeconds, eventFeed.SimTimeSeconds);
        IReadOnlyList<LedgerEntryDto> ledger = await backend.GetLedgerAsync(0, Math.Max(1, now + 1), ct).ConfigureAwait(false);
        if (settlementStatus.SettledEvents > 0 && ledger.Count == 0)
        {
            return;
        }
        long stamp = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_lastTimestamp, stamp).TotalSeconds;
        double? batches = _lastIngest is { } previous && elapsed > 0 ? (stats.Batches - previous.Batches) / elapsed : null;
        double? readings = _lastIngest is { } prior && elapsed > 0 ? (stats.Readings - prior.Readings) / elapsed : null;
        await store.AppendAsync(new ReplayFrame(now, snapshot, deviceRows, await pools.ConfigureAwait(false), eligibilityRows,
            eventFeed, forecastFeed, ledger, settlementStatus, stats, await published.ConfigureAwait(false),
            await lag.ConfigureAwait(false), batches, readings, await controls.ConfigureAwait(false),
            utilityFleet), ct)
            .ConfigureAwait(false);
        _lastTime = now;
        _lastIngest = stats;
        _lastTimestamp = stamp;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Replay recording will retry: {Reason}")]
    private partial void LogRetry(string reason);
}
