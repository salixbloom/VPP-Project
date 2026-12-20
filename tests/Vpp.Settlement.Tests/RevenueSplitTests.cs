using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Settlement.Tests;

[Trait("Category", "Financial")]
public sealed class RevenueSplitTests
{
    [Fact]
    public void The_two_shares_always_sum_back_to_the_total_exactly()
    {
        (decimal customer, decimal vpp) = RevenueSplit.Split(100.00m, 70m);

        customer.ShouldBe(70.00m);
        vpp.ShouldBe(30.00m);
        (customer + vpp).ShouldBe(100.00m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(33)]
    [InlineData(99)]
    [InlineData(100)]
    public void The_two_shares_sum_to_the_total_exactly_across_a_percentage_sweep(int percent)
    {
        (decimal customer, decimal vpp) = RevenueSplit.Split(123.45m, percent);

        (customer + vpp).ShouldBe(123.45m);
    }

    [Fact]
    public void A_zero_percent_customer_share_pays_the_VPP_everything()
    {
        (decimal customer, decimal vpp) = RevenueSplit.Split(50.00m, 0m);

        customer.ShouldBe(0m);
        vpp.ShouldBe(50.00m);
    }

    [Fact]
    public void A_hundred_percent_customer_share_pays_the_customer_everything()
    {
        (decimal customer, decimal vpp) = RevenueSplit.Split(50.00m, 100m);

        customer.ShouldBe(50.00m);
        vpp.ShouldBe(0m);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void An_out_of_range_percentage_is_rejected(int percent)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => RevenueSplit.Split(1m, percent));
    }
}
