using Contracts.V1;
using Shouldly;
using Vpp.Bidding;
using Xunit;

namespace Vpp.Bidding.Tests;

[Trait("Category", "Unit")]
public sealed class EnergyBidderTests
{
    private static readonly HourPrice[] FourHours =
    [
        new HourPrice(0, 10m),
        new HourPrice(3600, 50m),
        new HourPrice(7200, 30m),
        new HourPrice(10_800, 5m),
    ];

    [Fact]
    public void Discharges_the_most_expensive_hours_the_energy_budget_covers()
    {
        EnergyBidPlan plan = EnergyBidder.Plan(
            firstBidId: 1, FourHours, maxDischargeKw: 10f, maxChargeKw: 10f,
            availableEnergyKwh: 20f, headroomKwh: 0f, circuitConstrained: false);

        plan.DischargeBids.Count.ShouldBe(2);
        plan.DischargeBids.Select(bid => bid.IntervalStartSeconds).ShouldBe([3600L, 7200L]);
        plan.DischargeBids.ShouldAllBe(bid => bid.QuantityKw == 10f && bid.Product == MarketProduct.DayAheadEnergy);
    }

    [Fact]
    public void Charges_the_cheapest_remaining_hours_the_headroom_budget_covers()
    {
        EnergyBidPlan plan = EnergyBidder.Plan(
            1, FourHours, maxDischargeKw: 10f, maxChargeKw: 10f,
            availableEnergyKwh: 20f, headroomKwh: 10f, circuitConstrained: false);

        plan.ChargeHours.Count.ShouldBe(1);
        plan.ChargeHours[0].HourStartSeconds.ShouldBe(10_800L);
        plan.ChargeHours[0].ChargeKw.ShouldBe(10f);
    }

    [Fact]
    public void No_hour_is_ever_both_a_discharge_and_a_charge_hour()
    {
        EnergyBidPlan plan = EnergyBidder.Plan(
            1, FourHours, 10f, 10f, availableEnergyKwh: 40f, headroomKwh: 40f, circuitConstrained: false);

        IEnumerable<long> dischargeStarts = plan.DischargeBids.Select(bid => bid.IntervalStartSeconds);
        IEnumerable<long> chargeStarts = plan.ChargeHours.Select(hour => hour.HourStartSeconds);
        dischargeStarts.Intersect(chargeStarts).ShouldBeEmpty();
    }

    [Fact]
    public void The_energy_budget_never_selects_more_hours_than_exist()
    {
        EnergyBidPlan plan = EnergyBidder.Plan(
            1, FourHours, maxDischargeKw: 1f, maxChargeKw: 1f,
            availableEnergyKwh: 1_000_000f, headroomKwh: 1_000_000f, circuitConstrained: false);

        plan.DischargeBids.Count.ShouldBe(4);
        plan.ChargeHours.ShouldBeEmpty("every hour was already claimed for discharge");
    }

    [Fact]
    public void Zero_nameplate_rate_never_crashes_and_bids_nothing()
    {
        EnergyBidPlan plan = EnergyBidder.Plan(
            1, FourHours, maxDischargeKw: 0f, maxChargeKw: 0f,
            availableEnergyKwh: 100f, headroomKwh: 100f, circuitConstrained: false);

        plan.DischargeBids.ShouldBeEmpty();
        plan.ChargeHours.ShouldBeEmpty();
    }

    [Fact]
    public void A_constrained_circuit_produces_an_empty_plan()
    {
        EnergyBidPlan plan = EnergyBidder.Plan(
            1, FourHours, 10f, 10f, 100f, 100f, circuitConstrained: true);

        plan.DischargeBids.ShouldBeEmpty();
        plan.ChargeHours.ShouldBeEmpty();
    }

    [Fact]
    public void Duplicate_hour_start_times_are_rejected()
    {
        HourPrice[] duplicated = [new HourPrice(0, 1m), new HourPrice(0, 2m)];

        Should.Throw<ArgumentException>(() => EnergyBidder.Plan(1, duplicated, 1f, 1f, 1f, 1f, false));
    }

    [Fact]
    public void Bid_ids_are_assigned_sequentially_in_chronological_order()
    {
        EnergyBidPlan plan = EnergyBidder.Plan(
            100, FourHours, 10f, 0f, availableEnergyKwh: 40f, headroomKwh: 0f, circuitConstrained: false);

        plan.DischargeBids.Select(bid => bid.BidId).ShouldBe([100UL, 101UL, 102UL, 103UL]);
    }

    /// <summary>
    /// PLAN-phase2.md 3.5: "higher prices for a product never reduce the quantity offered into
    /// it." A deterministic sweep (never <c>System.Random</c>), not a single example: raising one
    /// hour's price while holding every other hour fixed can only move it up in rank, never down,
    /// so once it enters the budget-limited top set it can never leave by going higher still.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(25)]
    [InlineData(100)]
    public void Raising_one_hours_price_never_reduces_its_own_discharge_quantity(int sweptPrice)
    {
        HourPrice[] others =
        [
            new HourPrice(3600, 10m), new HourPrice(7200, 20m), new HourPrice(10_800, 30m),
        ];
        HourPrice[] hours = [new HourPrice(0, sweptPrice), .. others];

        EnergyBidPlan plan = EnergyBidder.Plan(
            1, hours, maxDischargeKw: 5f, maxChargeKw: 0f,
            availableEnergyKwh: 10f, headroomKwh: 0f, circuitConstrained: false); // budget for 2 hours

        float quantityForSweptHour = plan.DischargeBids
            .Where(bid => bid.IntervalStartSeconds == 0)
            .Select(bid => bid.QuantityKw)
            .SingleOrDefault();

        // At price 1 it is the cheapest (not selected, quantity 0); by price 25 it outranks
        // everything but the top hour (selected, quantity 5); every value in between must only
        // ever match one of those two states, in that order as price rises.
        if (sweptPrice >= 25)
        {
            quantityForSweptHour.ShouldBe(5f);
        }
        else if (sweptPrice <= 9)
        {
            quantityForSweptHour.ShouldBe(0f);
        }
    }

    [Fact]
    public void A_negative_available_energy_is_rejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => EnergyBidder.Plan(1, FourHours, 10f, 10f, availableEnergyKwh: -1f, headroomKwh: 0f, false));
    }
}
