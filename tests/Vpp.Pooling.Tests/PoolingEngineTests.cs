using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Vpp.Pooling;
using Vpp.Rules;
using Xunit;

namespace Vpp.Pooling.Tests;

/// <summary>
/// <c>PLAN-phase2.md</c> 2.5's tests: every pool meets the minimum; no device in two pools; a
/// constrained circuit is never poolable (decision 0057's reading of "respecting circuit
/// limits" - see there for why this is binary rather than a kW comparison); losing a device
/// triggers rebalance or an at-risk flag; adding devices never reduces pooled capacity
/// (metamorphic); pools stay valid under heavy dropout (<c>Chaos</c>).
/// </summary>
public sealed class PoolingEngineTests
{
    private readonly record struct DeviceSpec(uint DeviceId, uint CircuitId, float MaxDischargeKw, bool Enrolled);

    private static (DeviceRegistry Registry, FleetState Fleet) BuildFleet(IEnumerable<DeviceSpec> devices)
    {
        DeviceSpec[] specs = [.. devices];

        DeviceRegistry registry = new();
        Registry published = new();
        foreach (DeviceSpec spec in specs)
        {
            published.Devices.Add(new DeviceInfo
            {
                DeviceId = spec.DeviceId,
                HomeId = spec.DeviceId, // one device per home - irrelevant to these tests
                Kind = DeviceKind.Battery,
                Enrolled = spec.Enrolled,
                MaxChargeKw = spec.MaxDischargeKw,
                MaxDischargeKw = spec.MaxDischargeKw,
            });

            // HomeId is reused as DeviceId above, so every device needs its own HomeInfo row.
            published.Homes.Add(new HomeInfo { HomeId = spec.DeviceId, CircuitId = spec.CircuitId });
        }

        registry.Load(published);

        FleetState fleet = new(registry);
        foreach (DeviceSpec spec in specs)
        {
            fleet.Record(new DeviceReading
            {
                DeviceId = spec.DeviceId,
                SimTimeSeconds = 0,
                PowerKw = -spec.MaxDischargeKw,
            });
        }

        return (registry, fleet);
    }

    private static Pool PoolFor(IReadOnlyList<Pool> pools, uint circuitId) =>
        pools.Single(p => p.CircuitId == circuitId);

    [Trait("Category", "Regulatory")]
    [Fact]
    public void Every_poolable_pool_meets_the_minimum_facility_count_and_capacity()
    {
        DeviceSpec[] devices =
        [
            new(1, CircuitId: 10, MaxDischargeKw: 40f, Enrolled: true),
            new(2, CircuitId: 10, MaxDischargeKw: 40f, Enrolled: true),
            new(3, CircuitId: 10, MaxDischargeKw: 40f, Enrolled: true), // circuit 10: 120 kW, eligible
            new(4, CircuitId: 20, MaxDischargeKw: 50f, Enrolled: true), // circuit 20: one facility, 50 kW
            new(5, CircuitId: 30, MaxDischargeKw: 40f, Enrolled: true),
            new(6, CircuitId: 30, MaxDischargeKw: 40f, Enrolled: true), // circuit 30: 80 kW, two facilities
        ];
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(devices);
        PoolingEngine engine = new(registry, fleet, new CircuitConstraintTracker());

        IReadOnlyList<Pool> pools = engine.BuildPools(0, RulesProfile.RtoBaaja2108);

        pools.Count.ShouldBe(3);

        Pool eligible = PoolFor(pools, 10);
        eligible.IsPoolable.ShouldBeTrue();
        eligible.Aggregation.EligibleFacilityCount.ShouldBe(3);
        eligible.Aggregation.EligibleCapacityKw.ShouldBe(120.0);

        Pool tooFew = PoolFor(pools, 20);
        tooFew.IsPoolable.ShouldBeFalse();
        tooFew.Aggregation.Reasons.ShouldContain(AggregationReason.TooFewFacilities);

        Pool belowCapacity = PoolFor(pools, 30);
        belowCapacity.IsPoolable.ShouldBeFalse();
        belowCapacity.Aggregation.Reasons.ShouldContain(AggregationReason.BelowMinimumCapacity);
        belowCapacity.Aggregation.Reasons.ShouldNotContain(AggregationReason.TooFewFacilities);
    }

    [Trait("Category", "Regulatory")]
    [Fact]
    public void No_device_appears_in_two_pools()
    {
        DeviceSpec[] devices =
        [
            new(1, 10, 60f, true), new(2, 10, 60f, true),
            new(3, 20, 60f, true), new(4, 20, 60f, true),
        ];
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(devices);
        PoolingEngine engine = new(registry, fleet, new CircuitConstraintTracker());

        IReadOnlyList<Pool> pools = engine.BuildPools(0, RulesProfile.RtoBaaja2108);

        uint[] allMembers = [.. pools.SelectMany(p => p.DeviceIds)];
        allMembers.ShouldBe(allMembers.Distinct(), ignoreOrder: true);
        allMembers.Length.ShouldBe(4);
    }

    /// <summary>
    /// Decision 0057: a circuit's absolute headroom is not representable from <c>Contracts</c>
    /// at all, so "respecting circuit limits" is this binary exclusion - the whole of what a
    /// <c>GridConstraint</c> can support, checked here rather than assumed.
    /// </summary>
    [Trait("Category", "Regulatory")]
    [Fact]
    public void A_constrained_circuit_is_never_poolable_even_with_ample_capacity()
    {
        DeviceSpec[] devices = [new(1, 10, 60f, true), new(2, 10, 60f, true), new(3, 10, 60f, true)];
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(devices);
        CircuitConstraintTracker constraints = new();
        constraints.Record(new GridConstraint { CircuitId = 10, Constrained = true, LoadingFraction = 1.2f });
        PoolingEngine engine = new(registry, fleet, constraints);

        Pool pool = engine.BuildPools(0, RulesProfile.RtoBaaja2108).Single();

        pool.Aggregation.IsEligible.ShouldBeTrue("ample capacity on its own would qualify");
        pool.CircuitConstrained.ShouldBeTrue();
        pool.IsPoolable.ShouldBeFalse();
    }

    [Trait("Category", "Regulatory")]
    [Fact]
    public void A_pool_is_poolable_again_once_its_circuit_leaves_the_constrained_state()
    {
        DeviceSpec[] devices = [new(1, 10, 60f, true), new(2, 10, 60f, true)];
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(devices);
        CircuitConstraintTracker constraints = new();
        constraints.Record(new GridConstraint { CircuitId = 10, Constrained = true });
        constraints.Record(new GridConstraint { CircuitId = 10, Constrained = false });
        PoolingEngine engine = new(registry, fleet, constraints);

        engine.BuildPools(0, RulesProfile.RtoBaaja2108).Single().IsPoolable.ShouldBeTrue();
    }

    [Trait("Category", "Regulatory")]
    [Theory]
    [InlineData(80f, 30f, true)] // 110 kW total; losing the 80 kW member drops to 30, below 100.
    [InlineData(60f, 60f, true)] // 120 kW total; losing either 60 kW member drops to 60, below 100.
    public void At_risk_reflects_whether_losing_the_largest_member_breaks_the_minimum(
        float firstKw, float secondKw, bool expectedAtRisk)
    {
        DeviceSpec[] devices = [new(1, 10, firstKw, true), new(2, 10, secondKw, true)];
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(devices);
        PoolingEngine engine = new(registry, fleet, new CircuitConstraintTracker());

        Pool pool = engine.BuildPools(0, RulesProfile.RtoBaaja2108).Single();

        pool.Aggregation.IsEligible.ShouldBeTrue();
        pool.AtRisk.ShouldBe(expectedAtRisk);
    }

    [Trait("Category", "Regulatory")]
    [Fact]
    public void At_risk_is_false_when_losing_the_largest_member_would_not_break_the_minimum()
    {
        // 180 kW across three 60 kW members: losing the largest (60) leaves 120, still >= 100.
        DeviceSpec[] devices = [new(1, 10, 60f, true), new(2, 10, 60f, true), new(3, 10, 60f, true)];
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(devices);
        PoolingEngine engine = new(registry, fleet, new CircuitConstraintTracker());

        Pool pool = engine.BuildPools(0, RulesProfile.RtoBaaja2108).Single();

        pool.Aggregation.IsEligible.ShouldBeTrue();
        pool.AtRisk.ShouldBeFalse();
    }

    [Trait("Category", "Regulatory")]
    [Fact]
    public void An_already_ineligible_pool_is_never_at_risk()
    {
        // One facility only: ineligible outright, nothing left to "risk" losing.
        DeviceSpec[] devices = [new(1, 10, 60f, true)];
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(devices);
        PoolingEngine engine = new(registry, fleet, new CircuitConstraintTracker());

        Pool pool = engine.BuildPools(0, RulesProfile.RtoBaaja2108).Single();

        pool.Aggregation.IsEligible.ShouldBeFalse();
        pool.AtRisk.ShouldBeFalse();
    }

    /// <summary>Metamorphic: adding an eligible device can only ever raise a pool's capacity.</summary>
    [Trait("Category", "Regulatory")]
    [Fact]
    public void Adding_an_eligible_device_never_reduces_pooled_capacity()
    {
        DeviceSpec[] before = [new(1, 10, 60f, true), new(2, 10, 60f, true)];
        (DeviceRegistry beforeRegistry, FleetState beforeFleet) = BuildFleet(before);
        PoolingEngine beforeEngine = new(beforeRegistry, beforeFleet, new CircuitConstraintTracker());
        double beforeCapacity = beforeEngine.BuildPools(0, RulesProfile.RtoBaaja2108)
            .Single(p => p.CircuitId == 10).Aggregation.EligibleCapacityKw;

        DeviceSpec[] after = [.. before, new DeviceSpec(3, 10, 25f, true)];
        (DeviceRegistry afterRegistry, FleetState afterFleet) = BuildFleet(after);
        PoolingEngine afterEngine = new(afterRegistry, afterFleet, new CircuitConstraintTracker());
        double afterCapacity = afterEngine.BuildPools(0, RulesProfile.RtoBaaja2108)
            .Single(p => p.CircuitId == 10).Aggregation.EligibleCapacityKw;

        afterCapacity.ShouldBe(beforeCapacity + 25.0);
        afterCapacity.ShouldBeGreaterThanOrEqualTo(beforeCapacity);
    }

    [Trait("Category", "Regulatory")]
    [Fact]
    public void A_circuit_with_no_eligible_device_has_no_pool()
    {
        // Unenrolled: never eligible, so circuit 10 has nothing to report at all.
        DeviceSpec[] devices = [new(1, 10, 60f, Enrolled: false)];
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(devices);
        PoolingEngine engine = new(registry, fleet, new CircuitConstraintTracker());

        engine.BuildPools(0, RulesProfile.RtoBaaja2108).ShouldBeEmpty();
    }

    /// <summary>
    /// Dispatch asks for one circuit at a time, so that answer must match the city-wide one exactly,
    /// including member order, which decides who is called first among equal devices.
    /// </summary>
    [Trait("Category", "Equivalence")]
    [Fact]
    public void One_circuits_pool_is_identical_to_its_entry_in_the_city_wide_build()
    {
        const uint EmptyCircuit = 5;
        const uint ConstrainedCircuit = 2;
        Registry published = new();
        for (uint home = 1; home <= 60; home++)
        {
            published.Homes.Add(new HomeInfo { HomeId = home, CircuitId = (home % 5) + 1 });
        }

        // Listed in descending ID order with two devices a home, so registry order is not ID order.
        for (uint id = 120; id >= 1; id--)
        {
            uint home = ((id - 1) % 60) + 1;
            published.Devices.Add(new DeviceInfo
            {
                DeviceId = id,
                HomeId = home,
                Kind = DeviceKind.Battery,
                Enrolled = id % 7 != 0 && (home % 5) + 1 != EmptyCircuit,
                MaxChargeKw = 5f,
                MaxDischargeKw = 3f + (id % 4),
            });
        }

        DeviceRegistry registry = new();
        registry.Load(published);
        FleetState fleet = new(registry);
        for (uint id = 1; id <= 125; id++) // 121-125 are not in the registry
        {
            if (id % 11 != 0) // some devices have never reported
            {
                fleet.Record(new DeviceReading { DeviceId = id, SimTimeSeconds = id % 3 * 200 });
            }
        }

        CircuitConstraintTracker constraints = new();
        constraints.Record(new GridConstraint { CircuitId = ConstrainedCircuit, Constrained = true });
        PoolingEngine engine = new(registry, fleet, constraints);

        foreach (RulesProfile profile in (RulesProfile[])[RulesProfile.RtoBaaja2108, RulesProfile.SpokaneToday])
        {
            foreach (long now in (long[])[0, 350, 450, 10_000])
            {
                IReadOnlyList<Pool> city = engine.BuildPools(now, profile);
                for (uint circuit = 0; circuit <= 6; circuit++)
                {
                    Pool? one = engine.BuildPool(circuit, now, profile);
                    Pool[] expected = [.. city.Where(pool => pool.CircuitId == circuit)];

                    one.HasValue.ShouldBe(expected.Length == 1, $"circuit {circuit} at {now}");
                    if (one is { } pool)
                    {
                        pool.DeviceIds.ShouldBe(expected[0].DeviceIds);
                        pool.Aggregation.EligibleFacilityCount.ShouldBe(expected[0].Aggregation.EligibleFacilityCount);
                        pool.Aggregation.EligibleCapacityKw.ShouldBe(expected[0].Aggregation.EligibleCapacityKw);
                        pool.Aggregation.Reasons.ShouldBe(expected[0].Aggregation.Reasons);
                        pool.CircuitConstrained.ShouldBe(expected[0].CircuitConstrained);
                        pool.AtRisk.ShouldBe(expected[0].AtRisk);
                        pool.IsPoolable.ShouldBe(expected[0].IsPoolable);
                    }
                }
            }
        }

        engine.BuildPools(0, RulesProfile.RtoBaaja2108).Count.ShouldBeGreaterThan(1, "the comparison must cover real pools");
    }

    /// <summary>
    /// <c>PLAN-phase2.md</c> 2.5's <c>Chaos</c> variant - the first test anywhere in this
    /// solution tagged with that category. "With faults turned up, the VPP never commits what
    /// it can't deliver" (PLAN-phase2.md's own definition): as devices drop out one at a time
    /// (simulated via staleness, not deletion - a device going quiet, not vanishing from the
    /// registry), every pool returned at every step must still satisfy its own invariants. A
    /// deterministic sweep, not randomized: no property-testing library here, and
    /// <c>System.Random</c> is CA5394 even seeded (same reasoning as every other sweep test in
    /// this solution).
    /// </summary>
    [Trait("Category", "Chaos")]
    [Fact]
    public void Pools_stay_internally_consistent_under_heavy_sequential_dropout()
    {
        const int DeviceCount = 12;
        const uint CircuitId = 10;
        const float HorizonSeconds = 300f; // DecayPolicy.HorizonSeconds(DeviceKind.Battery)

        // Device i is recorded at sim time i * HorizonSeconds, so advancing "now" past
        // (i+1) * HorizonSeconds makes device i (and every earlier one) stale, one at a time, in
        // a controlled, repeatable order rather than all at once.
        DeviceSpec[] devices = [.. Enumerable.Range(0, DeviceCount)
            .Select(i => new DeviceSpec((uint)(i + 1), CircuitId, MaxDischargeKw: 20f, Enrolled: true))];

        DeviceRegistry registry = new();
        Registry published = new();
        foreach (DeviceSpec spec in devices)
        {
            published.Devices.Add(new DeviceInfo
            {
                DeviceId = spec.DeviceId,
                HomeId = spec.DeviceId,
                Kind = DeviceKind.Battery,
                Enrolled = true,
                MaxChargeKw = spec.MaxDischargeKw,
                MaxDischargeKw = spec.MaxDischargeKw,
            });
            published.Homes.Add(new HomeInfo { HomeId = spec.DeviceId, CircuitId = CircuitId });
        }

        registry.Load(published);

        FleetState fleet = new(registry);
        for (int i = 0; i < DeviceCount; i++)
        {
            fleet.Record(new DeviceReading
            {
                DeviceId = devices[i].DeviceId,
                SimTimeSeconds = (long)(i * HorizonSeconds),
                PowerKw = -devices[i].MaxDischargeKw,
            });
        }

        PoolingEngine engine = new(registry, fleet, new CircuitConstraintTracker());

        for (int stale = 0; stale <= DeviceCount; stale++)
        {
            // At now = stale * Horizon: device (stale - 1) has age exactly Horizon (confidence
            // exactly 0, stale); device `stale` has age exactly 0 (confidence exactly 1); every
            // later device was recorded after `now` and clamps to age 0 too. Every surviving
            // device is therefore at full confidence, not merely "not yet stale" - which is what
            // lets the capacity assertions below be exact rather than a tolerance band.
            long now = (long)(stale * HorizonSeconds);
            int expectedFresh = DeviceCount - stale;

            IReadOnlyList<Pool> pools = engine.BuildPools(now, RulesProfile.RtoBaaja2108);

            if (expectedFresh == 0)
            {
                pools.ShouldBeEmpty($"stale={stale}: nothing left to pool");
                continue;
            }

            Pool pool = pools.Single();
            pool.DeviceIds.Count.ShouldBe(expectedFresh, $"stale={stale}");
            pool.DeviceIds.Distinct().Count().ShouldBe(pool.DeviceIds.Count, $"stale={stale}: a device counted twice");
            pool.Aggregation.EligibleFacilityCount.ShouldBe(expectedFresh, $"stale={stale}");
            pool.Aggregation.EligibleCapacityKw.ShouldBe(expectedFresh * 20.0, $"stale={stale}");

            bool expectedEligible = expectedFresh >= RulesProfile.RtoBaaja2108.MinimumAggregationFacilities
                && expectedFresh * 20.0 >= RulesProfile.RtoBaaja2108.MinimumAggregationKw;
            pool.Aggregation.IsEligible.ShouldBe(expectedEligible, $"stale={stale}");

            // Never commits more than it can deliver: capacity never exceeds what the still-fresh
            // devices can actually supply, even as the fresh set shrinks underneath it.
            pool.Aggregation.EligibleCapacityKw.ShouldBeLessThanOrEqualTo(expectedFresh * 20.0, $"stale={stale}");
        }
    }
}
