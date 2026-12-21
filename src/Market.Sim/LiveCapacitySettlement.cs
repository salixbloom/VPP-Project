using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Contracts.V1;
using Market.Sim.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Vpp.Settlement;

namespace Market.Sim;

internal sealed record CapacitySettlementSettings(bool Enabled, decimal PriceUsdPerMwDay,
    decimal ShortfallUsdPerKw, decimal CustomerSharePercent)
{
    internal static CapacitySettlementSettings Read(IConfiguration configuration)
    {
        CapacitySettlementSettings settings = new(
            configuration.GetValue<bool>("LIVE_CAPACITY_SETTLEMENT"),
            configuration.GetValue("CAPACITY_PRICE_USD_PER_MW_DAY", 300m),
            configuration.GetValue("CAPACITY_SHORTFALL_USD_PER_KW", 0.01m),
            configuration.GetValue("CUSTOMER_SHARE_PERCENT", 80m));
        if (settings.PriceUsdPerMwDay < 0 || settings.ShortfallUsdPerKw < 0
            || settings.CustomerSharePercent is < 0 or > 100)
        {
            throw new InvalidOperationException("Capacity rates must be nonnegative and customer share between zero and 100.");
        }

        return settings;
    }
}

internal sealed record EventDeviceDelivery(uint DeviceId, uint HomeId, float CommittedKw, decimal MeasuredKwh);
internal sealed record CompletedCapacityEvent(uint CircuitId, long TriggerSimTimeSeconds, uint DurationSeconds,
    IReadOnlyList<EventDeviceDelivery> Devices);
internal sealed record CapacityEventFeed(string Profile, IReadOnlyList<CompletedCapacityEvent> Events);
internal sealed record CapacitySettlementStatus(bool Enabled, decimal PriceUsdPerMwDay,
    decimal ShortfallUsdPerKw, decimal CustomerSharePercent, int SettledEvents);

/// <summary>Turns a scheduled capacity commitment and actual metered delivery into ledger entries.</summary>
internal static class CapacityEventSettlement
{
    internal static IReadOnlyList<LedgerEntry> Calculate(CompletedCapacityEvent completed, CapacitySettlementSettings settings)
    {
        List<LedgerEntry> entries = [];
        foreach (EventDeviceDelivery device in completed.Devices)
        {
            Award award = new()
            {
                Product = MarketProduct.Capacity,
                IntervalStartSeconds = completed.TriggerSimTimeSeconds,
                IntervalDurationSeconds = completed.DurationSeconds,
                AwardedKw = device.CommittedKw,
                ClearingPriceUsd = settings.PriceUsdPerMwDay.ToString(CultureInfo.InvariantCulture),
            };
            decimal measuredKw = Math.Max(0m, device.MeasuredKwh * 3600m / completed.DurationSeconds);
            SettlementStatement statement = Settlements.SettleCapacity(award, measuredKw, settings.ShortfallUsdPerKw);
            entries.Add(Entry(device.DeviceId, LedgerServices.Capacity, statement, statement.RevenueUsd, settings));
            if (statement.PenaltyUsd > 0)
            {
                entries.Add(Entry(device.DeviceId, LedgerServices.CapacityPenalty, statement, -statement.PenaltyUsd, settings));
            }
        }

        return entries;
    }

    private static LedgerEntry Entry(uint deviceId, string service, SettlementStatement statement,
        decimal amount, CapacitySettlementSettings settings)
    {
        (decimal customer, decimal vpp) = RevenueSplit.Split(amount, settings.CustomerSharePercent);
        return new(deviceId, service, statement.IntervalStartSeconds, statement.IntervalDurationSeconds, customer, vpp);
    }
}

internal sealed partial class LiveCapacitySettlement(
    IHttpClientFactory clients, TimescaleSettlementLedger ledger, CapacitySettlementSettings settings,
    ILogger<LiveCapacitySettlement> logger) : BackgroundService
{
    private readonly HashSet<(uint Circuit, long Start)> _processed = [];
    private volatile int _settledEvents;

    internal CapacitySettlementStatus Status => new(settings.Enabled, settings.PriceUsdPerMwDay,
        settings.ShortfallUsdPerKw, settings.CustomerSharePercent, _settledEvents);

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
                using HttpClient client = clients.CreateClient("vpp-ingest");
                CapacityEventFeed? feed = await client.GetFromJsonAsync<CapacityEventFeed>("/settlement-events", stoppingToken)
                    .ConfigureAwait(false);
                if (feed?.Profile == "RtoBaaja2108")
                {
                    foreach (CompletedCapacityEvent completed in feed.Events)
                    {
                        var key = (completed.CircuitId, completed.TriggerSimTimeSeconds);
                        if (_processed.Contains(key))
                        {
                            continue;
                        }

                        await ledger.AppendBatchAsync(CapacityEventSettlement.Calculate(completed, settings), stoppingToken)
                            .ConfigureAwait(false);

                        _processed.Add(key);
                        _settledEvents = _processed.Count;
                        LogSettled(completed.CircuitId, completed.TriggerSimTimeSeconds, completed.Devices.Count);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested
                && ex is HttpRequestException or JsonException or NpgsqlException or TaskCanceledException)
            {
                LogRetry(ex.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Settled capacity event {CircuitId} at {StartSeconds}s for {Devices} devices")]
    private partial void LogSettled(uint circuitId, long startSeconds, int devices);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Capacity settlement will retry: {Reason}")]
    private partial void LogRetry(string reason);
}
