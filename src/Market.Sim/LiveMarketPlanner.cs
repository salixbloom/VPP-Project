using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vpp.Bidding;
using Vpp.Market;
using Vpp.Settlement;

namespace Market.Sim;

internal sealed record LiveMarketSettings(string Product, uint DurationSeconds, float LimitKw, int MaximumCalls,
    float Margin, decimal Price, decimal RealTimePrice, double UtilityPeakKw)
{
    internal bool Enabled => Product.Length != 0;

    internal static LiveMarketSettings Read(IConfiguration config, CapacitySettlementSettings capacity)
    {
        string product = config["LIVE_MARKET_PRODUCT"] ?? "";
        uint duration = LiveProducts.IsHourly(product) ? 3600u : config.GetValue("MARKET_DURATION_SECONDS", 600u);
        decimal price = product switch
        {
            LiveProducts.DayAheadEnergy => config.GetValue("MARKET_ENERGY_PRICE", 80m),
            LiveProducts.Reserves => config.GetValue("MARKET_RESERVES_PRICE", 20m),
            LiveProducts.UtilityEvent => config.GetValue("UTILITY_EVENT_RATE", 0.5m),
            _ => capacity.PriceUsdPerMwDay,
        };
        LiveMarketSettings settings = new(product, duration, config.GetValue("MARKET_LIMIT_KW", 200f),
            config.GetValue("MARKET_MAX_CALLS", 2), config.GetValue("MARKET_SAFETY_MARGIN", 0.15f),
            price, config.GetValue("MARKET_REALTIME_PRICE", 100m), config.GetValue("UTILITY_PEAK_KW", 50d));
        if (product is not ("" or LiveProducts.Capacity or LiveProducts.DayAheadEnergy or LiveProducts.Reserves or LiveProducts.UtilityEvent)
            || duration is < 300 or > 86400 || duration % 300 != 0 || !float.IsFinite(settings.LimitKw)
            || settings.LimitKw <= 0 || settings.MaximumCalls <= 0 || !float.IsFinite(settings.Margin)
            || (product != LiveProducts.DayAheadEnergy && settings.Price < 0)
            || settings.Margin is < 0 or >= 1 || !double.IsFinite(settings.UtilityPeakKw) || settings.UtilityPeakKw <= 0)
        {
            throw new InvalidOperationException("Invalid live market configuration.");
        }

        return settings;
    }
}

internal sealed record MarketCircuitCandidate(uint CircuitId, float AvailableKw, float RatedKw,
    double? MeteredLoadKw, IReadOnlyList<uint> DeviceIds);
internal sealed record MarketCandidateFeed(string Profile, long SimTimeSeconds, IReadOnlyList<MarketCircuitCandidate> Circuits);
internal sealed record MarketForecastPoint(long SimTimeSeconds, float? P90Kw, long? IssuedAtSeconds);
internal sealed record MarketForecastSeries(uint CircuitId, IReadOnlyList<MarketForecastPoint> Points);
internal sealed record MarketForecastFeed(long SimTimeSeconds, IReadOnlyList<MarketForecastSeries> Series);
internal sealed record MarketCallTerms(string Product, ulong BidId, float ForecastKw,
    decimal ClearingPriceUsd, decimal RealTimePriceUsdPerMwh = 0);
internal sealed record ScheduledMarketCall(uint CircuitId, long TriggerSimTimeSeconds, float TargetKw,
    uint DurationSeconds, MarketCallTerms Market);

/// <summary>Forms and clears real bids against block prices before asking ingest to schedule their delivery.</summary>
internal static class LiveBidPlanner
{
    internal static ScheduledMarketCall? Plan(MarketCircuitCandidate candidate, float p90, long start,
        ulong bidId, LiveMarketSettings settings)
    {
        float feasible = Math.Min(settings.LimitKw, Math.Min(p90, candidate.AvailableKw));
        if (!float.IsFinite(feasible) || feasible <= 0)
        {
            return null;
        }

        if (settings.Product == LiveProducts.UtilityEvent)
        {
            return candidate.MeteredLoadKw >= settings.UtilityPeakKw
                ? new(candidate.CircuitId, start, feasible * (1 - settings.Margin), settings.DurationSeconds,
                    new(LiveProducts.UtilityEvent, bidId, p90, settings.Price)) : null;
        }

        Bid? bid = settings.Product switch
        {
            LiveProducts.Capacity => CapacityBidder.Bid(bidId, start, settings.DurationSeconds, feasible, settings.Margin, false),
            LiveProducts.Reserves => ReservesBidder.Bid(bidId, start, feasible, 0, settings.Margin, false),
            LiveProducts.DayAheadEnergy => EnergyBidder.Plan(bidId, [new HourPrice(start, settings.Price)],
                feasible * (1 - settings.Margin), 0, feasible, 0, false).DischargeBids is { Count: > 0 } bids ? bids[0] : null,
            _ => null,
        };
        if (bid is null || bid.QuantityKw <= 0)
        {
            return null;
        }

        PriceProduct product = bid.Product switch
        {
            MarketProduct.Capacity => PriceProduct.Capacity,
            MarketProduct.Reserves => PriceProduct.Reserves,
            _ => PriceProduct.DayAheadEnergy,
        };
        HistoricalReplay prices = new([new PriceInterval(product, DateTimeOffset.FromUnixTimeSeconds(start),
            TimeSpan.FromSeconds(bid.IntervalDurationSeconds), settings.Price)]);
        IReadOnlyList<Award> awards = MarketClearing.Clear([bid], prices);
        if (awards.Count == 0)
        {
            return null;
        }

        Award award = awards[0];
        return new(candidate.CircuitId, award.IntervalStartSeconds, award.AwardedKw,
            award.IntervalDurationSeconds, new(settings.Product, award.BidId, p90,
                decimal.Parse(award.ClearingPriceUsd, CultureInfo.InvariantCulture), settings.RealTimePrice));
    }
}

internal sealed partial class LiveMarketPlanner(IHttpClientFactory clients, LiveMarketSettings settings,
    ILogger<LiveMarketPlanner> logger) : BackgroundService
{
    private readonly HashSet<uint> _scheduledCircuits = [];
    private long _lastForecastTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled)
        {
            return;
        }

        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        do
        {
            try
            {
                await PlanAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested
                && ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                LogRetry(ex.Message);
            }
        }
        while (_scheduledCircuits.Count < settings.MaximumCalls
            && await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task PlanAsync(CancellationToken ct)
    {
        using HttpClient client = clients.CreateClient(HttpClientNames.Ingest);
        MarketForecastFeed? forecast = await client.GetFromJsonAsync<MarketForecastFeed>("/forecast", ct)
            .ConfigureAwait(false);
        if (forecast is null || forecast.SimTimeSeconds <= _lastForecastTime)
        {
            return;
        }

        // There is no positive forecast to commit yet. Avoid rebuilding the entire fleet's
        // duration-specific candidate list at every wall-clock poll while the sim is slow.
        if (!forecast.Series.Any(series => series.Points.Any(point => point.P90Kw > 0)))
        {
            _lastForecastTime = forecast.SimTimeSeconds;
            return;
        }

        MarketCandidateFeed? candidates = await client.GetFromJsonAsync<MarketCandidateFeed>(
            $"/market/candidates?duration={settings.DurationSeconds}&energyOnly={settings.Product == LiveProducts.DayAheadEnergy}", ct).ConfigureAwait(false);
        if (candidates is null || (settings.Product == LiveProducts.UtilityEvent ? candidates.Profile != "SpokaneToday"
            : candidates.Profile != "RtoBaaja2108"))
        {
            return;
        }

        _lastForecastTime = forecast.SimTimeSeconds;
        int alignment = LiveProducts.IsHourly(settings.Product) ? 3600 : 300;
        int leadSeconds = settings.Product == LiveProducts.UtilityEvent ? 60 : 300;
        long start = ((Math.Max(600, candidates.SimTimeSeconds + leadSeconds) + alignment - 1) / alignment) * alignment;
        foreach (MarketCircuitCandidate candidate in candidates.Circuits.OrderByDescending(circuit => circuit.AvailableKw)
            .ThenBy(circuit => circuit.CircuitId))
        {
            if (_scheduledCircuits.Count >= settings.MaximumCalls)
            {
                break;
            }

            if (_scheduledCircuits.Contains(candidate.CircuitId))
            {
                continue;
            }

            float? p90 = forecast.Series.FirstOrDefault(series => series.CircuitId == candidate.CircuitId)?.Points
                    .Where(point => point.P90Kw.HasValue && point.IssuedAtSeconds <= candidates.SimTimeSeconds)
                    .MaxBy(point => point.IssuedAtSeconds)?.P90Kw;
            if (p90 is not { } estimate)
            {
                continue;
            }

            ulong bidId = ((ulong)start << 32) | candidate.CircuitId;
            if (LiveBidPlanner.Plan(candidate, estimate, start, bidId, settings) is not { } call)
            {
                continue;
            }

            using HttpResponseMessage response = await client.PostAsJsonAsync("/market/calls", call, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                _scheduledCircuits.Add(candidate.CircuitId);
                LogAward(call.Market.Product, call.CircuitId, call.TargetKw, call.TriggerSimTimeSeconds);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Market cleared {Product} call for circuit {Circuit} at {TargetKw} kW, sim second {Start}")]
    private partial void LogAward(string product, uint circuit, float targetKw, long start);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Market planning will retry: {Reason}")]
    private partial void LogRetry(string reason);
}
