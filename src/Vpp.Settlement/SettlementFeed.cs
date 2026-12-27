namespace Vpp.Settlement;

// The /settlement-events feed: Vpp.Ingest writes it and Market.Sim reads it, so its shape lives here once.

/// <summary>What a call was sold as. <see cref="Product"/> is one of <see cref="LedgerServices"/>.</summary>
public sealed record MarketCallTerms(string Product, ulong BidId, float ForecastKw,
    decimal ClearingPriceUsd, decimal RealTimePriceUsdPerMwh = 0);

/// <summary>One device's share of what was measured for a call.</summary>
public sealed record EventDeviceDelivery(uint DeviceId, uint HomeId, float CommittedKw, decimal MeasuredKwh, bool NetMetered = false);

/// <summary>One finished call, or one day's access fees, ready to settle.</summary>
public sealed record SettlementEvent(uint CircuitId, long TriggerSimTimeSeconds, uint DurationSeconds,
    IReadOnlyList<EventDeviceDelivery> Devices, MarketCallTerms? Market = null, float TargetKw = 0);

/// <summary>Everything ready to settle so far, and the rules profile it ran under.</summary>
public sealed record SettlementEventFeed(string Profile, IReadOnlyList<SettlementEvent> Events);
