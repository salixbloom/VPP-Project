using Contracts.V1;
using Shouldly;
using Vpp.Dispatch;
using Vpp.Fleet;
using Xunit;

namespace Vpp.Dispatch.Tests;

[Trait("Category", "Unit")]
public sealed class DispatcherTests
{
    private static (DeviceRegistry Registry, FleetState Fleet) BuildFleet(params DeviceInfo[] devices)
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { devices } });
        FleetState fleet = new(registry);
        foreach (DeviceInfo device in devices)
        {
            fleet.Record(new DeviceReading
            {
                DeviceId = device.DeviceId,
                SimTimeSeconds = 0,
                StateOfChargeFraction = 0.8f,
            });
        }

        return (registry, fleet);
    }

    [Fact]
    public void A_valid_request_produces_a_command_with_a_unique_id()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(
            new DeviceInfo { DeviceId = 1, Enrolled = true, MaxDischargeKw = 5f });
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        IReadOnlyList<DispatchOutcome> outcomes = dispatcher.Dispatch([1], -2f, startTimeSeconds: 0, durationSeconds: 300);

        outcomes.Count.ShouldBe(1);
        outcomes[0].Denial.ShouldBe(DenialReason.None);
        outcomes[0].Command.ShouldNotBeNull();
        outcomes[0].Command!.DeviceId.ShouldBe(1u);
        outcomes[0].Command!.SetpointKw.ShouldBe(-2f);
        outcomes[0].Command!.DurationSeconds.ShouldBe(300u);
    }

    [Fact]
    public void Command_ids_are_unique_across_calls()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(
            new DeviceInfo { DeviceId = 1, Enrolled = true, MaxDischargeKw = 5f });
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        ulong first = dispatcher.Dispatch([1], -1f, 0, 60)[0].Command!.CommandId;
        ulong second = dispatcher.Dispatch([1], -1f, 100, 60)[0].Command!.CommandId;

        second.ShouldNotBe(first);
    }

    [Fact]
    public void A_denied_device_is_reported_but_does_not_block_the_others_in_the_same_request()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(
            new DeviceInfo { DeviceId = 1, Enrolled = false },
            new DeviceInfo { DeviceId = 2, Enrolled = true, MaxDischargeKw = 5f });
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        IReadOnlyList<DispatchOutcome> outcomes = dispatcher.Dispatch([1, 2], -1f, 0, 60);

        outcomes.Single(o => o.DeviceId == 1).Denial.ShouldBe(DenialReason.NotEnrolled);
        outcomes.Single(o => o.DeviceId == 2).Denial.ShouldBe(DenialReason.None);
    }

    [Fact]
    public void A_denied_command_is_never_recorded_in_event_history()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(
            new DeviceInfo { DeviceId = 1, Enrolled = false });
        EventHistory history = new();
        Dispatcher dispatcher = new(registry, fleet, history);

        dispatcher.Dispatch([1], -1f, 0, 60);

        history.EventsOnSameDay(1, 0).ShouldBe(0, "a denied request must not count toward the daily limit");
    }

    [Fact]
    public void CircuitFor_delegates_to_the_registry()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Homes = { new HomeInfo { HomeId = 1, CircuitId = 9 } },
            Devices = { new DeviceInfo { DeviceId = 1, HomeId = 1 } },
        });
        Dispatcher dispatcher = new(registry, new FleetState(registry), new EventHistory());

        dispatcher.CircuitFor(1).ShouldBe(9u);
        dispatcher.CircuitFor(999).ShouldBeNull();
    }

    private static (DeviceRegistry Registry, FleetState Fleet) BuildFleetOnCircuit(uint circuitId, params DeviceInfo[] devices)
    {
        DeviceRegistry registry = new();
        Registry published = new();
        foreach (DeviceInfo device in devices)
        {
            published.Devices.Add(device);
            published.Homes.Add(new HomeInfo { HomeId = device.DeviceId, CircuitId = circuitId });
        }

        registry.Load(published);
        FleetState fleet = new(registry);
        foreach (DeviceInfo device in devices)
        {
            fleet.Record(new DeviceReading { DeviceId = device.DeviceId, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });
        }

        return (registry, fleet);
    }

    /// <summary>PLAN-phase2.md 2.7 (decision 0059): no dispatch worsens a constrained circuit.</summary>
    [Fact]
    public void A_device_on_a_constrained_circuit_is_denied()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleetOnCircuit(
            9, new DeviceInfo { DeviceId = 1, HomeId = 1, Enrolled = true, MaxDischargeKw = 5f });
        CircuitConstraintTracker constraints = new();
        constraints.Record(new GridConstraint { CircuitId = 9, Constrained = true });
        Dispatcher dispatcher = new(registry, fleet, new EventHistory(), constraints);

        DispatchOutcome outcome = dispatcher.Dispatch([1], -2f, 0, 60)[0];

        outcome.Denial.ShouldBe(DenialReason.CircuitConstrained);
        outcome.Command.ShouldBeNull();
    }

    [Fact]
    public void A_denial_for_a_constrained_circuit_is_never_recorded_in_event_history()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleetOnCircuit(
            9, new DeviceInfo { DeviceId = 1, HomeId = 1, Enrolled = true, MaxDischargeKw = 5f });
        CircuitConstraintTracker constraints = new();
        constraints.Record(new GridConstraint { CircuitId = 9, Constrained = true });
        EventHistory history = new();
        Dispatcher dispatcher = new(registry, fleet, history, constraints);

        dispatcher.Dispatch([1], -2f, 0, 60);

        history.EventsOnSameDay(1, 0).ShouldBe(0);
    }

    [Fact]
    public void A_device_on_an_unconstrained_circuit_is_unaffected_by_the_tracker()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleetOnCircuit(
            9, new DeviceInfo { DeviceId = 1, HomeId = 1, Enrolled = true, MaxDischargeKw = 5f });
        Dispatcher dispatcher = new(registry, fleet, new EventHistory(), new CircuitConstraintTracker());

        dispatcher.Dispatch([1], -2f, 0, 60)[0].Denial.ShouldBe(DenialReason.None);
    }

    [Fact]
    public void Omitting_the_tracker_entirely_never_denies_on_circuit_constraint_grounds()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleetOnCircuit(
            9, new DeviceInfo { DeviceId = 1, HomeId = 1, Enrolled = true, MaxDischargeKw = 5f });
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        dispatcher.Dispatch([1], -2f, 0, 60)[0].Denial.ShouldBe(DenialReason.None);
    }

    [Fact]
    public void A_device_with_no_resolvable_circuit_is_not_denied_as_constrained()
    {
        // No HomeInfo at all - CircuitFor cannot resolve anything, so there is nothing to check
        // against (decision 0059's "unrepresentable, not wrong", same stance as decision 0057).
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Devices = { new DeviceInfo { DeviceId = 1, Enrolled = true, MaxDischargeKw = 5f } },
        });
        FleetState fleet = new(registry);
        fleet.Record(new DeviceReading { DeviceId = 1, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });
        CircuitConstraintTracker constraints = new();
        constraints.Record(new GridConstraint { CircuitId = 9, Constrained = true });
        Dispatcher dispatcher = new(registry, fleet, new EventHistory(), constraints);

        dispatcher.Dispatch([1], -2f, 0, 60)[0].Denial.ShouldBe(DenialReason.None);
    }
}
