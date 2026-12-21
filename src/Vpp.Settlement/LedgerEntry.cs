namespace Vpp.Settlement;

/// <summary>
/// Well-known <see cref="LedgerEntry.Service"/> values. A plain string, not
/// <c>Contracts.V1.MarketProduct</c>, because the ledger also needs to be able to name things
/// that are not wholesale products at all - mirroring decision 0063's reasoning for
/// <c>UtilityEventPayment</c> not reusing <c>MarketProduct</c> either.
/// </summary>
public static class LedgerServices
{
    public const string DayAheadEnergy = "DayAheadEnergy";
    public const string RealTimeEnergy = "RealTimeEnergy";
    public const string Capacity = "Capacity";
    public const string CapacityPenalty = "CapacityPenalty";
    public const string Reserves = "Reserves";
}

/// <summary>
/// PLAN-phase2.md 3.6: one append-only settlement ledger entry - device, service, interval,
/// amount, split between customer and VPP shares (decision 0066).
/// </summary>
public sealed record LedgerEntry(
    uint DeviceId,
    string Service,
    long IntervalStartSeconds,
    uint IntervalDurationSeconds,
    decimal CustomerShareUsd,
    decimal VppShareUsd)
{
    /// <summary>The whole settled amount for this device, service and interval.</summary>
    public decimal TotalUsd => CustomerShareUsd + VppShareUsd;
}
