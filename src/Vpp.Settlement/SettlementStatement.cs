using Contracts.V1;

namespace Vpp.Settlement;

/// <summary>PLAN-phase2.md 3.2: one settlement statement, one product, one interval.</summary>
public sealed record SettlementStatement(
    MarketProduct Product, long IntervalStartSeconds, uint IntervalDurationSeconds,
    decimal RevenueUsd, decimal PenaltyUsd)
{
    /// <summary>What the VPP is actually owed for this interval - revenue minus any penalty.</summary>
    public decimal NetUsd => RevenueUsd - PenaltyUsd;
}
