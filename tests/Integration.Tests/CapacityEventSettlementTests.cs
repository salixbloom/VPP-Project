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

    [Theory]
    [InlineData("Capacity")]
    [InlineData("DayAheadEnergy")]
    [InlineData("Reserves")]
    [InlineData("UtilityEvent")]
    public void Forecast_and_market_award_bound_a_live_call(string product)
    {
        uint duration = product is "DayAheadEnergy" or "Reserves" ? 3600u : 600u;
        LiveMarketSettings settings = new(product, duration, 200, 1, 0.2f, 80m, 100m, 50);
        MarketCircuitCandidate candidate = new(1, 180, 300, 100, [1, 2]);
        ScheduledMarketCall? call = LiveBidPlanner.Plan(candidate, 100, 3600, 1, settings);
        call.ShouldNotBeNull();
        call.TargetKw.ShouldBe(80, 0.001f);
        call.Market.ForecastKw.ShouldBe(100);
        call.DurationSeconds.ShouldBe(duration);
        call.Market.Product.ShouldBe(product);
        LiveBidPlanner.Plan(candidate, 0, 3600, 1, settings).ShouldBeNull();
        if (product == "UtilityEvent")
        {
            LiveBidPlanner.Plan(candidate with { MeteredLoadKw = 49 }, 100, 3600, 1, settings).ShouldBeNull();
        }
    }

    [Fact]
    public void Utility_and_wholesale_settlements_apply_product_rules_and_preserve_money()
    {
        CapacitySettlementSettings settings = new(true, 300m, 0.01m, 80m);
        CompletedCapacityEvent energy = new(1, 3600, 3600, [new(1, 1, 50, 40m), new(2, 2, 50, 50m, true)],
            new("DayAheadEnergy", 1, 100, 80m, 100m), 120);
        IReadOnlyList<LedgerEntry> entries = CapacityEventSettlement.Calculate(energy, settings);
        entries.ShouldNotContain(entry => entry.DeviceId == 2);
        entries.Single(entry => entry.DeviceId == 1).TotalUsd.ShouldBe(3m);
        entries.Single(entry => entry.DeviceId == 0).CustomerShareUsd.ShouldBe(0);
        entries.Sum(entry => entry.CustomerShareUsd + entry.VppShareUsd).ShouldBe(entries.Sum(entry => entry.TotalUsd));
        CompletedCapacityEvent utility = energy with
        {
            Market = new("UtilityEvent", 2, 100, 0.5m),
        };
        IReadOnlyList<LedgerEntry> utilityEntries = CapacityEventSettlement.Calculate(utility, settings);
        utilityEntries.Sum(entry => entry.CustomerShareUsd).ShouldBe(45m);
        utilityEntries.Sum(entry => entry.VppShareUsd).ShouldBe(0);
    }
}
