using Contracts.V1;
using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Settlement.Tests;

/// <summary>
/// PLAN-phase2.md 3.6: "a net-metered battery earns capacity and reserve revenue but not
/// wholesale energy revenue for the same interval."
/// </summary>
[Trait("Category", "Unit")]
public sealed class NetMeteringRuleTests
{
    [Theory]
    [InlineData(MarketProduct.DayAheadEnergy)]
    [InlineData(MarketProduct.RealTimeEnergy)]
    public void A_net_metered_device_is_not_payable_for_either_energy_product(MarketProduct product)
    {
        NetMeteringRule.IsPayable(netMetered: true, product).ShouldBeFalse();
    }

    [Theory]
    [InlineData(MarketProduct.Capacity)]
    [InlineData(MarketProduct.Reserves)]
    public void A_net_metered_device_still_earns_capacity_and_reserves(MarketProduct product)
    {
        NetMeteringRule.IsPayable(netMetered: true, product).ShouldBeTrue();
    }

    [Theory]
    [InlineData(MarketProduct.DayAheadEnergy)]
    [InlineData(MarketProduct.RealTimeEnergy)]
    [InlineData(MarketProduct.Capacity)]
    [InlineData(MarketProduct.Reserves)]
    public void A_device_that_is_not_net_metered_is_always_payable(MarketProduct product)
    {
        NetMeteringRule.IsPayable(netMetered: false, product).ShouldBeTrue();
    }

    [Fact]
    public void The_retail_credit_is_the_real_Avista_WA_residential_rate_times_delivered_energy()
    {
        // 2025 Avista Corp WA residential: $384,862,100 revenue / 2,718,096,000 kWh - the real
        // rate data/eia861.py computes from the genuinely public EIA-861 sales file (decision
        // 0066), not a fabricated number.
        decimal avistaWaResidentialRateUsdPerKwh = 384_862_100m / 2_718_096_000m;

        decimal credit = NetMeteringRule.RetailCreditUsd(10m, avistaWaResidentialRateUsdPerKwh);

        credit.ShouldBe(10m * avistaWaResidentialRateUsdPerKwh);
        credit.ShouldBeInRange(1.40m, 1.43m, "sanity: about 14 cents/kWh times 10 kWh");
    }
}
