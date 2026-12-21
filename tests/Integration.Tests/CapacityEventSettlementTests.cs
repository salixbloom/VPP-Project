using Market.Sim;
using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Integration.Tests;

[Trait("Category", "Financial")]
public sealed class CapacityEventSettlementTests
{
    [Fact]
    public void Recorded_delivery_produces_revenue_and_shortfall_penalty_with_exact_split()
    {
        CompletedCapacityEvent completed = new(1, 600, 600, [new(1, 1, 100, 5m)]);
        CapacitySettlementSettings settings = new(true, 300m, 0.01m, 80m);
        IReadOnlyList<LedgerEntry> entries = CapacityEventSettlement.Calculate(completed, settings);
        entries.Count.ShouldBe(2);
        LedgerEntry revenue = entries.Single(e => e.Service == LedgerServices.Capacity);
        revenue.TotalUsd.ShouldBe(100m / 1000m * (600m / 86400m) * 300m);
        LedgerEntry penalty = entries.Single(e => e.Service == LedgerServices.CapacityPenalty);
        penalty.TotalUsd.ShouldBe(-0.7m);
        (entries.Sum(e => e.CustomerShareUsd) + entries.Sum(e => e.VppShareUsd))
            .ShouldBe(entries.Sum(e => e.TotalUsd));
    }
}
