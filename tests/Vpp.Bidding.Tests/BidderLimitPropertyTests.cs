using Contracts.V1;
using Shouldly;
using Vpp.Bidding;
using Xunit;

namespace Vpp.Bidding.Tests;

/// <summary>
/// PLAN-phase2.md 3.5: "every bid respects device limits, state-of-charge limits, comfort bands,
/// EV deadlines and circuit headroom (property test, checked independently of the bidder)."
/// <para>
/// Comfort bands and EV deadlines are not exercised here, and that is a finding, not an
/// oversight: decision 0055 already established that <c>Contracts.V1.DeviceInfo</c> carries no
/// comfort-band or EV-deadline fields at all, so <c>Vpp.Dispatch</c> cannot enforce them either.
/// The same gap applies here for the same reason - there is nothing in the wire schema for a
/// bidder to read. What is representable (nameplate rate, state-of-charge-derived energy
/// budgets, and circuit headroom) is checked below, deterministically, against bounds computed
/// independently of each bidder's own formula - a nameplate ceiling, an energy-budget ceiling,
/// and the constrained-circuit flag - rather than by re-deriving the bidder's arithmetic and
/// comparing it to itself.
/// </para>
/// </summary>
[Trait("Category", "Property")]
public sealed class BidderLimitPropertyTests
{
    private static readonly float[] P90Sweep = [0f, 1f, 10f, 100f, 1000f];
    private static readonly float[] MarginSweep = [0f, 0.1f, 0.25f, 0.5f, 0.9f];
    private static readonly float[] NameplateSweep = [0f, 1f, 5f, 50f];
    private static readonly float[] EnergySweep = [0f, 0.5f, 5f, 500f];

    [Fact]
    public void CapacityBids_never_exceed_P90_across_the_full_margin_sweep()
    {
        foreach (float p90 in P90Sweep)
        {
            foreach (float margin in MarginSweep)
            {
                Bid? bid = CapacityBidder.Bid(1, 0, 1, p90, margin, circuitConstrained: false);

                (bid?.QuantityKw ?? 0f).ShouldBeLessThanOrEqualTo(p90, $"p90={p90}, margin={margin}");
            }
        }
    }

    [Fact]
    public void ReservesBids_never_exceed_the_P90_headroom_across_the_full_sweep()
    {
        float[] committedSweep = [0f, 10f, 100f, 1000f];
        foreach (float p90 in P90Sweep)
        {
            foreach (float committed in committedSweep)
            {
                foreach (float margin in MarginSweep)
                {
                    Bid? bid = ReservesBidder.Bid(1, 0, p90, committed, margin, circuitConstrained: false);

                    float headroom = Math.Max(0f, p90 - committed);
                    (bid?.QuantityKw ?? 0f).ShouldBeLessThanOrEqualTo(
                        headroom, $"p90={p90}, committed={committed}, margin={margin}");
                }
            }
        }
    }

    [Fact]
    public void Every_discharge_bid_never_exceeds_its_own_nameplate_rate()
    {
        HourPrice[] hours = [.. Enumerable.Range(0, 24).Select(hour => new HourPrice(hour * 3600L, hour + 1))];

        foreach (float nameplate in NameplateSweep)
        {
            foreach (float energy in EnergySweep)
            {
                EnergyBidPlan plan = EnergyBidder.Plan(1, hours, nameplate, 0f, energy, 0f, circuitConstrained: false);

                plan.DischargeBids.ShouldAllBe(
                    bid => bid.QuantityKw <= nameplate, $"nameplate={nameplate}, energy={energy}");
            }
        }
    }

    [Fact]
    public void The_energy_committed_to_discharge_never_exceeds_the_available_state_of_charge_budget()
    {
        HourPrice[] hours = [.. Enumerable.Range(0, 24).Select(hour => new HourPrice(hour * 3600L, hour + 1))];

        foreach (float nameplate in NameplateSweep)
        {
            foreach (float energy in EnergySweep)
            {
                EnergyBidPlan plan = EnergyBidder.Plan(1, hours, nameplate, 0f, energy, 0f, circuitConstrained: false);

                double committedKwh = plan.DischargeBids.Sum(bid => (double)bid.QuantityKw);
                committedKwh.ShouldBeLessThanOrEqualTo(energy, $"nameplate={nameplate}, energy={energy}");
            }
        }
    }

    [Fact]
    public void A_constrained_circuit_produces_no_bids_from_any_bidder_across_the_full_sweep()
    {
        HourPrice[] hours = [new HourPrice(0, 10m), new HourPrice(3600, 20m)];

        foreach (float p90 in P90Sweep)
        {
            foreach (float margin in MarginSweep)
            {
                CapacityBidder.Bid(1, 0, 1, p90, margin, circuitConstrained: true).ShouldBeNull();
                ReservesBidder.Bid(1, 0, p90, 0f, margin, circuitConstrained: true).ShouldBeNull();
            }
        }

        foreach (float nameplate in NameplateSweep)
        {
            EnergyBidder.Plan(1, hours, nameplate, nameplate, 1000f, 1000f, circuitConstrained: true)
                .DischargeBids.ShouldBeEmpty();
        }
    }
}
