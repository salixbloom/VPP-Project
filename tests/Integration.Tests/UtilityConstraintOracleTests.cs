using Contracts.V1;
using Shouldly;
using Sim.Grid;
using Sim.Host;
using Vpp.Dispatch;
using Vpp.Fleet;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// <c>PLAN-phase2.md</c> 2.7's <c>Oracle</c> test - the first in this solution tagged with that
/// category: "no circuit exceeds its rating because of VPP dispatch," checked by comparing what
/// the VPP believes (<see cref="CircuitConstraintTracker"/>, fed a real <see cref="GridConstraint"/>)
/// against sim truth (<see cref="GridMonitor"/>, fed the same loading <see cref="GridMonitor"/>
/// would see for real), rather than asserting the tracker's own boolean in isolation.
/// <para>
/// No broker, no database: this is a synthetic correspondence check, not an end-to-end run, so it
/// carries no <c>Integration</c> tag and needs no Docker - only <c>Sim.Host</c>'s
/// <c>InternalsVisibleTo</c> (already granted to this project) to reach
/// <see cref="RatedGridRun.CreateConstraint"/>, the same conversion the real publisher uses.
/// </para>
/// </summary>
[Trait("Category", "Oracle")]
public sealed class UtilityConstraintOracleTests
{
    private static (DeviceRegistry Registry, FleetState Fleet) BuildFleetOnCircuit(uint circuitId)
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Homes = { new HomeInfo { HomeId = 1, CircuitId = circuitId } },
            Devices = { new DeviceInfo { DeviceId = 1, HomeId = 1, Enrolled = true, MaxDischargeKw = 5f } },
        });
        FleetState fleet = new(registry);
        fleet.Record(new DeviceReading { DeviceId = 1, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });
        return (registry, fleet);
    }

    [Fact]
    public void A_circuit_the_sim_truth_marks_overloaded_is_refused_additional_vpp_dispatch()
    {
        // One circuit rated 50 kW (ratings in city order: transformers, circuits, substations).
        GridRatings ratings = new([100f], [50f], [200f]);
        GridMonitor monitor = new(ratings);

        // Sim truth: 75 kW drawn on a 50 kW circuit - a genuine overload, not a fabricated flag.
        monitor.Observe(stepEndSeconds: 60, stepSeconds: 60,
            transformerKw: [40.0], circuitKw: [75.0], substationKw: [40.0]);

        monitor.Transitions.Length.ShouldBe(1, "the circuit just entered overload, which is a transition");
        GridTransition transition = monitor.Transitions[0];
        transition.Loading.Overloaded.ShouldBeTrue("sanity: this scenario must actually be an overload");

        // The same conversion the real publisher (RatedGridRun.StepAndPublishAsync) uses, not a
        // hand-built GridConstraint that only coincidentally matches its shape.
        GridConstraint constraint = RatedGridRun.CreateConstraint(transition, netKw: 75);
        constraint.Constrained.ShouldBeTrue();

        CircuitConstraintTracker tracker = new();
        tracker.Record(constraint);

        (DeviceRegistry registry, FleetState fleet) = BuildFleetOnCircuit(constraint.CircuitId);
        Dispatcher dispatcher = new(registry, fleet, new EventHistory(), tracker);

        // Charging would add to the overload. Discharging takes from it (decision 0096).
        DispatchOutcome charge = dispatcher.Dispatch([1], 2f, 0, 60)[0];
        charge.Denial.ShouldBe(DenialReason.CircuitConstrained);
        charge.Command.ShouldBeNull();
        dispatcher.Dispatch([1], -2f, 0, 60)[0].Denial.ShouldBe(DenialReason.None);

        // The same circuit overloaded by exports is the other way round: more discharge would worsen it.
        tracker.Record(RatedGridRun.CreateConstraint(transition, netKw: -75));
        dispatcher.Dispatch([1], -2f, 0, 60)[0].Denial.ShouldBe(DenialReason.CircuitConstrained);
    }

    [Fact]
    public void A_circuit_within_its_rating_is_not_constrained_and_ordinary_dispatch_proceeds()
    {
        GridRatings ratings = new([100f], [50f], [200f]);
        GridMonitor monitor = new(ratings);

        // Sim truth: 30 kW on a 50 kW circuit - comfortably within rating.
        monitor.Observe(60, 60, [40.0], [30.0], [40.0]);

        monitor.Transitions.Length.ShouldBe(0, "it never entered an overloaded state, so there is no transition");
        monitor.Circuits[0].Overloaded.ShouldBeFalse();

        // No transition ever arrived to record - matches sim truth exactly, not an assumption.
        CircuitConstraintTracker tracker = new();

        (DeviceRegistry registry, FleetState fleet) = BuildFleetOnCircuit(circuitId: 1);
        Dispatcher dispatcher = new(registry, fleet, new EventHistory(), tracker);

        dispatcher.Dispatch([1], -2f, 0, 60)[0].Denial.ShouldBe(DenialReason.None);
    }
}
