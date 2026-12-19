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
}
