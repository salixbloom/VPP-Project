using Contracts.V1;
using Shouldly;
using Vpp.ClosedLoop;
using Vpp.Settlement;
using Xunit;

namespace Vpp.ClosedLoop.Tests;

/// <summary>PLAN-phase2.md 3.7: "under heavy faults, penalties rise but commitments never exceed the forecast."</summary>
[Trait("Category", "Chaos")]
public sealed class ChaosTests
{
    /// <summary>
    /// A deterministic sweep of worsening delivery shortfalls (never <c>System.Random</c>,
    /// matching this solution's Property-test convention): as "how heavy the fault is" increases,
    /// the penalty must only ever rise, while the capacity commitment itself - decided before any
    /// fault is known - never moves at all.
    /// </summary>
    [Theory]
    [InlineData(84f)] // no shortfall at all
    [InlineData(60f)]
    [InlineData(30f)]
    [InlineData(0f)] // every device offline during the event - the heaviest fault
    public void Worsening_delivery_faults_never_reduce_the_penalty_and_never_change_the_commitment(
        float measuredKwDuringStress)
    {
        LoopInputs inputs = LoopInputsBuilder.Baseline(LoopInputsBuilder.BaselinePrices())
            with
        {
            AvailableEnergyKwh = 1_000_000f, // capacity bids its full forecast, unconstrained by energy
            MeasuredKwDuringCapacityStress = (decimal)measuredKwDuringStress,
        };

        LoopOutcome outcome = ClosedLoopOrchestrator.Run(inputs);

        Award capacityAward = outcome.Awards.Single(award => award.Product == MarketProduct.Capacity);
        SettlementStatement capacityStatement = outcome.Statements.Single(statement => statement.Product == MarketProduct.Capacity);

        // The commitment is decided from the forecast alone, before any fault is observed - it
        // must never exceed the forecast, and a worse fault must never be able to shrink or grow
        // it after the fact.
        capacityAward.AwardedKw.ShouldBeLessThanOrEqualTo(84f, "the forecast's own P90");
        capacityAward.AwardedKw.ShouldBe(84f, "unaffected by a fault discovered only during settlement");

        decimal expectedShortfall = Math.Max(0m, 84m - (decimal)measuredKwDuringStress);
        capacityStatement.PenaltyUsd.ShouldBe(expectedShortfall * 15m);
    }

    [Fact]
    public void A_heavier_fault_strictly_increases_the_penalty_across_the_whole_sweep()
    {
        decimal[] penalties =
        [
            .. new[] { 84f, 60f, 30f, 0f }.Select(measured =>
            {
                LoopInputs inputs = LoopInputsBuilder.Baseline(LoopInputsBuilder.BaselinePrices())
                    with
                {
                    AvailableEnergyKwh = 1_000_000f,
                    MeasuredKwDuringCapacityStress = (decimal)measured,
                };
                return ClosedLoopOrchestrator.Run(inputs)
                    .Statements.Single(statement => statement.Product == MarketProduct.Capacity).PenaltyUsd;
            }),
        ];

        // Strictly increasing as the fault worsens (measured delivery falls): 0, 360, 810, 1260.
        for (int i = 1; i < penalties.Length; i++)
        {
            penalties[i].ShouldBeGreaterThan(penalties[i - 1]);
        }
    }

    [Fact]
    public void Fewer_eligible_devices_during_a_fault_never_lets_the_commitment_exceed_the_shrunken_forecast()
    {
        // A second kind of fault: devices going offline, not just underdelivering - the forecast
        // itself is clamped lower, and the commitment must follow it down, never exceed it.
        LoopInputs healthyFleet = LoopInputsBuilder.Baseline(LoopInputsBuilder.BaselinePrices())
            with
        { AvailableEnergyKwh = 1_000_000f, TotalEligibleRatedKw = 1000f };
        LoopInputs faultedFleet = healthyFleet with { TotalEligibleRatedKw = 50f };

        Award healthyAward = ClosedLoopOrchestrator.Run(healthyFleet)
            .Awards.Single(award => award.Product == MarketProduct.Capacity);
        Award faultedAward = ClosedLoopOrchestrator.Run(faultedFleet)
            .Awards.Single(award => award.Product == MarketProduct.Capacity);

        faultedAward.AwardedKw.ShouldBeLessThanOrEqualTo(50f);
        faultedAward.AwardedKw.ShouldBeLessThan(healthyAward.AwardedKw);
    }
}
