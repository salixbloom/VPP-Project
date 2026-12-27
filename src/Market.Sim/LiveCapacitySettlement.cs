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
    /// <summary>
    /// What the VPP pays for each kWh a call falls short: a year of capacity payments spread over 30 hours, as PJM
    /// does, with the capacity price standing in for its cost of new entry (decision 0096).
    /// </summary>
    internal decimal EmergencyShortfallUsdPerKwh => PriceUsdPerMwDay * 365m / 30m / 1000m;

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

internal sealed record EventDeviceDelivery(uint DeviceId, uint HomeId, float CommittedKw, decimal MeasuredKwh, bool NetMetered = false);
internal sealed record CompletedCapacityEvent(uint CircuitId, long TriggerSimTimeSeconds, uint DurationSeconds,
    IReadOnlyList<EventDeviceDelivery> Devices, MarketCallTerms? Market = null, float TargetKw = 0);
internal sealed record CapacityEventFeed(string Profile, IReadOnlyList<CompletedCapacityEvent> Events);
internal sealed record CapacitySettlementStatus(bool Enabled, decimal PriceUsdPerMwDay,
    decimal ShortfallUsdPerKw, decimal CustomerSharePercent, int SettledEvents, string? Product = null,
    int AccessFees = 0, decimal EmergencyShortfallUsdPerKwh = 0);

/// <summary>Turns a scheduled capacity commitment and actual metered delivery into ledger entries.</summary>
internal static class CapacityEventSettlement
{
    internal static IReadOnlyList<LedgerEntry> Calculate(CompletedCapacityEvent completed, CapacitySettlementSettings settings)
    {
        string product = completed.Market?.Product ?? LiveProducts.Capacity;
        if (product == LiveProducts.Access)
        {
            // The market pays for standby all day. The owner gets a fixed fee out of it and the VPP keeps the rest.
            decimal fee = completed.Market!.ClearingPriceUsd;
            return [.. completed.Devices.Select(device => new LedgerEntry(device.DeviceId, product, completed.TriggerSimTimeSeconds,
                completed.DurationSeconds, fee, ((decimal)device.CommittedKw / 1000m * settings.PriceUsdPerMwDay) - fee))];
        }

        if (product == LiveProducts.Emergency)
        {
            return SettleEmergency(completed, settings);
        }

        if (product == LiveProducts.UtilityEvent)
        {
            return [.. completed.Devices.Select(device => SettleUtilityEvent(completed, device))];
        }

        List<LedgerEntry> entries = [];
        List<EventDeviceDelivery> devices = [.. completed.Devices];
        if (completed.Market is not null)
        {
            float remaining = Math.Max(0, completed.TargetKw - devices.Sum(device => device.CommittedKw));
            if (remaining > 0.001f)
            {
                devices.Add(new EventDeviceDelivery(0, 0, remaining, 0));
            }
        }

        foreach (EventDeviceDelivery device in devices)
        {
            MarketProduct marketProduct = Enum.Parse<MarketProduct>(product);
            if (!NetMeteringRule.IsPayable(device.NetMetered, marketProduct))
            {
                continue;
            }

            Award award = new()
            {
                Product = marketProduct,
                IntervalStartSeconds = completed.TriggerSimTimeSeconds,
                IntervalDurationSeconds = completed.DurationSeconds,
                AwardedKw = device.CommittedKw,
                ClearingPriceUsd = (completed.Market?.ClearingPriceUsd ?? settings.PriceUsdPerMwDay).ToString(CultureInfo.InvariantCulture),
            };
            decimal measuredKw = Math.Max(0m, device.MeasuredKwh * 3600m / completed.DurationSeconds);
            SettlementStatement statement = marketProduct switch
            {
                MarketProduct.Capacity => Settlements.SettleCapacity(award, measuredKw, settings.ShortfallUsdPerKw),
                MarketProduct.DayAheadEnergy => Settlements.SettleEnergy(award, completed.Market!.RealTimePriceUsdPerMwh, device.MeasuredKwh),
                MarketProduct.Reserves => Settlements.SettleReserves(award),
                _ => throw new InvalidOperationException("Unsupported settlement product."),
            };
            string suffix = device.DeviceId == 0 ? $"/Circuit{completed.CircuitId}" : "";
            entries.Add(Entry(device.DeviceId, product + suffix, statement, statement.RevenueUsd, settings));
            if (statement.PenaltyUsd > 0)
            {
                entries.Add(Entry(device.DeviceId, LedgerServices.CapacityPenalty + suffix, statement, -statement.PenaltyUsd, settings with { CustomerSharePercent = 0 }));
            }
        }

        return entries;
    }

    private static LedgerEntry SettleUtilityEvent(CompletedCapacityEvent completed, EventDeviceDelivery device)
    {
        UtilityEventPayment payment = SpokaneTodayProgram.Pay(
            new PeakEvent(completed.TriggerSimTimeSeconds, completed.TriggerSimTimeSeconds + completed.DurationSeconds),
            Math.Max(0, device.MeasuredKwh), completed.Market!.ClearingPriceUsd);
        return new(device.DeviceId, LiveProducts.UtilityEvent, completed.TriggerSimTimeSeconds,
            completed.DurationSeconds, payment.PaymentUsd, 0);
    }

    /// <summary>Owners are paid for what their batteries delivered. Only the VPP answers for what is missing.</summary>
    private static List<LedgerEntry> SettleEmergency(CompletedCapacityEvent completed, CapacitySettlementSettings settings)
    {
        List<LedgerEntry> entries = [.. completed.Devices.Where(device => device.MeasuredKwh > 0)
            .Select(device => new LedgerEntry(device.DeviceId, LiveProducts.Emergency, completed.TriggerSimTimeSeconds,
                completed.DurationSeconds, device.MeasuredKwh * completed.Market!.ClearingPriceUsd, 0))];
        decimal missingKwh = ((decimal)completed.TargetKw * completed.DurationSeconds / 3600m)
            - completed.Devices.Sum(device => Math.Max(0, device.MeasuredKwh));
        if (missingKwh > 0)
        {
            entries.Add(new LedgerEntry(0, $"{LedgerServices.CapacityPenalty}/Circuit{completed.CircuitId}",
                completed.TriggerSimTimeSeconds, completed.DurationSeconds, 0, -missingKwh * settings.EmergencyShortfallUsdPerKwh));
        }

        return entries;
    }

    private static LedgerEntry Entry(uint deviceId, string service, SettlementStatement statement,
        decimal amount, CapacitySettlementSettings settings)
    {
        (decimal customer, decimal vpp) = RevenueSplit.Split(amount, deviceId == 0 ? 0 : settings.CustomerSharePercent);
        return new(deviceId, service, statement.IntervalStartSeconds, statement.IntervalDurationSeconds, customer, vpp);
    }
}

internal sealed partial class LiveCapacitySettlement(
    IHttpClientFactory clients, TimescaleSettlementLedger ledger, CapacitySettlementSettings settings, LiveMarketSettings market,
    ILogger<LiveCapacitySettlement> logger) : BackgroundService
{
    private readonly HashSet<(uint Circuit, long Start, string? Product)> _processed = [];
    private volatile int _settledEvents;
    private volatile int _accessFees;

    internal CapacitySettlementStatus Status => new(settings.Enabled, settings.PriceUsdPerMwDay,
        settings.ShortfallUsdPerKw, settings.CustomerSharePercent, _settledEvents, market.Enabled ? market.Product : null,
        _accessFees, settings.EmergencyShortfallUsdPerKwh);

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
                await SettleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested
                && ex is HttpRequestException or JsonException or NpgsqlException or TaskCanceledException)
            {
                LogRetry(ex.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task SettleAsync(CancellationToken ct)
    {
        using HttpClient client = clients.CreateClient(HttpClientNames.Ingest);
        CapacityEventFeed? feed = await client.GetFromJsonAsync<CapacityEventFeed>("/settlement-events", ct)
            .ConfigureAwait(false);
        if (feed is null)
        {
            return;
        }

        foreach (CompletedCapacityEvent completed in feed.Events)
        {
            if (feed.Profile == "SpokaneToday" && completed.Market?.Product != LiveProducts.UtilityEvent)
            {
                continue;
            }

            // A circuit's access fee can start in the same second as a call.
            var key = (completed.CircuitId, completed.TriggerSimTimeSeconds, completed.Market?.Product);
            if (_processed.Contains(key))
            {
                continue;
            }

            await ledger.AppendBatchAsync(CapacityEventSettlement.Calculate(completed, settings), ct)
                .ConfigureAwait(false);

            _processed.Add(key);
            _accessFees = _processed.Count(item => item.Product == LiveProducts.Access);
            _settledEvents = _processed.Count;
            LogSettled(completed.CircuitId, completed.TriggerSimTimeSeconds, completed.Devices.Count);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Settled capacity event {CircuitId} at {StartSeconds}s for {Devices} devices")]
    private partial void LogSettled(uint circuitId, long startSeconds, int devices);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Capacity settlement will retry: {Reason}")]
    private partial void LogRetry(string reason);
}
