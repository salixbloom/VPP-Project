using Contracts.V1;
using Shouldly;
using Vpp.ClosedLoop;
using Vpp.Market;
using Vpp.Rules;
using Vpp.Settlement;
using Xunit;
using MarketProduct = Contracts.V1.MarketProduct;

namespace Vpp.ClosedLoop.Tests;

/// <summary>
/// PLAN-phase2.md 3.7: "sim to VPP (forecast to bids) to market to awards to dispatch to sim to
/// meter data to settlement," exercised as one fixed-seed scenario per profile - the
/// <c>ClosedLoop</c> test category's own name.
/// </summary>
[Trait("Category", "ClosedLoop")]
public sealed class ClosedLoopOrchestratorTests
{
    [Fact]
    public void The_wholesale_pipeline_bids_clears_settles_and_ledgers_every_award()
    {
        LoopInputs inputs = LoopInputsBuilder.Baseline(LoopInputsBuilder.BaselinePrices());

        LoopOutcome outcome = ClosedLoopOrchestrator.Run(inputs);

        // 2 energy discharge bids (hours 3600 and 7200, the pricier half of the energy budget),
        // 1 capacity bid, 1 reserves bid - all four cleared, since every bid prices at $0.00 and
        // every configured price is nonnegative.
        outcome.Bids.Count.ShouldBe(4);
        outcome.Awards.Count.ShouldBe(4);
        outcome.Statements.Count.ShouldBe(4);
        outcome.LedgerEntries.Count.ShouldBe(4, "net metering is off, so every statement is payable");
        outcome.ChargeHours.ShouldHaveSingleItem();
        outcome.ChargeHours[0].HourStartSeconds.ShouldBe(10_800L, "the cheapest hour left after discharge claimed the other three");
        outcome.UtilityPayments.ShouldBeEmpty("SpokaneToday's program never runs under a wholesale profile");

        // Reserves settles cleanly: 84 kW (forecast P90 after energy consumed the capacity
        // headroom to zero - see the energy-first sequencing test below) for 1 hour at $20/MWh.
        Award reservesAward = outcome.Awards.Single(award => award.Product == MarketProduct.Reserves);
        SettlementStatement reservesStatement = outcome.Statements.Single(statement => statement.Product == MarketProduct.Reserves);
        reservesAward.AwardedKw.ShouldBe(84f);
        reservesStatement.RevenueUsd.ShouldBe(1.68m);

        LedgerEntry reservesEntry = outcome.LedgerEntries.Single(entry => entry.Service == nameof(MarketProduct.Reserves));
        reservesEntry.TotalUsd.ShouldBe(1.68m);
        reservesEntry.CustomerShareUsd.ShouldBe(1.176m);
        reservesEntry.VppShareUsd.ShouldBe(0.504m);
    }

    [Fact]
    public void Energy_bidding_runs_before_capacity_so_a_fully_committed_energy_budget_leaves_nothing_for_capacity()
    {
        // The baseline's energy budget (20 kWh) is entirely claimed by its own two discharge
        // hours, leaving zero energy behind - so capacity's own bid, which is capped by what
        // remains, must be exactly zero even though the forecast itself is not.
        LoopInputs inputs = LoopInputsBuilder.Baseline(LoopInputsBuilder.BaselinePrices());

        LoopOutcome outcome = ClosedLoopOrchestrator.Run(inputs);

        Award capacityAward = outcome.Awards.Single(award => award.Product == MarketProduct.Capacity);
        capacityAward.AwardedKw.ShouldBe(0f);
    }

    [Fact]
    public void Leftover_energy_lets_capacity_bid_up_to_the_forecast()
    {
        LoopInputs inputs = LoopInputsBuilder.Baseline(LoopInputsBuilder.BaselinePrices())
            with
        {
            AvailableEnergyKwh = 1_000_000f, // energy bidding can never exhaust this
        };

        LoopOutcome outcome = ClosedLoopOrchestrator.Run(inputs);

        Award capacityAward = outcome.Awards.Single(award => award.Product == MarketProduct.Capacity);
        capacityAward.AwardedKw.ShouldBe(84f, "the forecast's own P90, unconstrained by energy this time");
    }

    [Fact]
    public void SpokaneToday_runs_an_entirely_different_pipeline_with_no_bids_at_all()
    {
        LoopInputs inputs = LoopInputsBuilder.Baseline(LoopInputsBuilder.BaselinePrices())
            with
        { Profile = RulesProfile.SpokaneToday };

        LoopOutcome outcome = ClosedLoopOrchestrator.Run(inputs);

        outcome.Bids.ShouldBeEmpty();
        outcome.Awards.ShouldBeEmpty();
        outcome.Statements.ShouldBeEmpty();
        outcome.LedgerEntries.ShouldBeEmpty();

        // Its own program still runs: one peak event (loading crossed 0.9 at t=60, dropped back
        // below at t=180), paid at the flat $0.35/kWh rate for the configured 10 kWh delivered.
        outcome.UtilityPayments.ShouldHaveSingleItem();
        outcome.UtilityPayments[0].EventStartSeconds.ShouldBe(60L);
        outcome.UtilityPayments[0].EventEndSeconds.ShouldBe(180L);
        outcome.UtilityPayments[0].PaymentUsd.ShouldBe(3.50m);
    }

    [Fact]
    public void Running_under_both_profiles_on_the_same_seed_produces_each_profiles_own_recorded_outcome()
    {
        // PLAN-phase2.md 3.7: "runs under both profiles." Same inputs apart from the profile
        // itself - the two outcomes differ exactly where the profile does, not by accident.
        HistoricalReplay prices = LoopInputsBuilder.BaselinePrices();
        LoopInputs rtoBaaja = LoopInputsBuilder.Baseline(prices);
        LoopInputs spokaneToday = rtoBaaja with { Profile = RulesProfile.SpokaneToday };

        LoopOutcome wholesaleOutcome = ClosedLoopOrchestrator.Run(rtoBaaja);
        LoopOutcome retailOutcome = ClosedLoopOrchestrator.Run(spokaneToday);

        wholesaleOutcome.Awards.ShouldNotBeEmpty();
        retailOutcome.Awards.ShouldBeEmpty();
        wholesaleOutcome.UtilityPayments.ShouldBeEmpty();
        retailOutcome.UtilityPayments.ShouldNotBeEmpty();
    }

    [Fact]
    public void A_net_metered_device_ledgers_capacity_and_reserves_but_not_energy()
    {
        LoopInputs inputs = LoopInputsBuilder.Baseline(LoopInputsBuilder.BaselinePrices())
            with
        { NetMetered = true };

        LoopOutcome outcome = ClosedLoopOrchestrator.Run(inputs);

        outcome.Awards.Count.ShouldBe(4, "clearing itself does not know about net metering - both energy hours, capacity and reserves all clear");
        outcome.LedgerEntries.Select(entry => entry.Service).ShouldBe(
            [nameof(MarketProduct.Capacity), nameof(MarketProduct.Reserves)], ignoreOrder: true);
    }
}
