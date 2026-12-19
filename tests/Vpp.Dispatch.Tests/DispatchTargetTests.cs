using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Xunit;

namespace Vpp.Dispatch.Tests;

[Trait("Category", "Unit")]
public sealed class DispatchTargetTests
{
    private static DeviceInfo Device(
        uint deviceId, float maxDischargeKw = 10f, double capacityKwh = 0, float reserveFloorFraction = 0f,
        bool enrolled = true) =>
        new()
        {
            DeviceId = deviceId,
            Enrolled = enrolled,
            MaxChargeKw = maxDischargeKw,
            MaxDischargeKw = maxDischargeKw,
            CapacityKwh = capacityKwh,
            ReserveFloorFraction = reserveFloorFraction,
        };

    private static (DeviceRegistry Registry, FleetState Fleet) BuildFleet(
        IEnumerable<(DeviceInfo Device, float StateOfChargeFraction)> devices)
    {
        (DeviceInfo Device, float StateOfChargeFraction)[] specs = [.. devices];
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { specs.Select(s => s.Device) } });
        FleetState fleet = new(registry);
        foreach ((DeviceInfo device, float soc) in specs)
        {
            fleet.Record(new DeviceReading { DeviceId = device.DeviceId, SimTimeSeconds = 0, StateOfChargeFraction = soc });
        }

        return (registry, fleet);
    }

    [Fact]
    public void A_single_device_with_ample_capacity_fully_meets_the_target()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet([(Device(1, maxDischargeKw: 10f), 0.8f)]);
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        DispatchTargetResult result = dispatcher.DispatchTarget([1], targetKw: 6f, startTimeSeconds: 0, durationSeconds: 60);

        result.AchievedKw.ShouldBe(6f);
        result.ShortfallKw.ShouldBe(0f);
        result.Outcomes.Single().Command!.SetpointKw.ShouldBe(-6f);
    }

    [Fact]
    public void The_target_is_split_across_members_largest_capacity_first()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(
        [
            (Device(1, maxDischargeKw: 5f), 0.8f),
            (Device(2, maxDischargeKw: 20f), 0.8f),
        ]);
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        DispatchTargetResult result = dispatcher.DispatchTarget([1, 2], targetKw: 20f, 0, 60);

        // Device 2 alone (20 kW available) covers the target - device 1 is never tried.
        result.Outcomes.Single().DeviceId.ShouldBe(2u);
        result.AchievedKw.ShouldBe(20f);
    }

    [Fact]
    public void A_shortfall_is_reported_when_the_pool_cannot_meet_the_target()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet([(Device(1, maxDischargeKw: 5f), 0.8f)]);
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        DispatchTargetResult result = dispatcher.DispatchTarget([1], targetKw: 20f, 0, 60);

        result.AchievedKw.ShouldBe(5f);
        result.ShortfallKw.ShouldBe(15f);
    }

    /// <summary>PLAN-phase2.md 2.6: "state of charge" must shrink the share offered to a low-SoC
    /// device below its raw nameplate/confidence availability, not merely reject it after the
    /// fact.</summary>
    [Fact]
    public void A_low_state_of_charge_device_is_offered_only_what_it_can_sustain_for_the_full_duration()
    {
        // 10 kWh capacity, 0.2 reserve floor, 0.3 SoC = 1 kWh of headroom. Over 3600 s (1 h),
        // that is 1 kW sustainable - far below its 10 kW nameplate.
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(
            [(Device(1, maxDischargeKw: 10f, capacityKwh: 10, reserveFloorFraction: 0.2f), 0.3f)]);
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        DispatchTargetResult result = dispatcher.DispatchTarget([1], targetKw: 10f, 0, durationSeconds: 3600);

        result.AchievedKw.ShouldBe(1f, 1e-4);
        result.Outcomes.Single().Command!.SetpointKw.ShouldBe(-1f, 1e-4);
    }

    /// <summary>PLAN-phase2.md 2.6: "backfill shortfalls from reserve devices" - a device denied
    /// for a reason the allocator could not have foreseen (an opt-out learned only through a real
    /// ack) has its share picked up by a candidate not already tried, not simply dropped.</summary>
    [Fact]
    public void A_denied_devices_share_is_backfilled_from_an_untried_reserve_candidate()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(
        [
            (Device(1, maxDischargeKw: 10f), 0.8f), // largest - tried first, then denied
            (Device(2, maxDischargeKw: 10f), 0.8f), // reserve - only needed for backfill
        ]);
        EventHistory history = new();
        history.RecordOptOut(deviceId: 1, simTimeSeconds: 0);
        Dispatcher dispatcher = new(registry, fleet, history);

        DispatchTargetResult result = dispatcher.DispatchTarget([1, 2], targetKw: 10f, 0, 60);

        result.Outcomes.Single(o => o.DeviceId == 1).Denial.ShouldBe(DenialReason.KnownOptedOut);
        DispatchOutcome backfilled = result.Outcomes.Single(o => o.DeviceId == 2);
        backfilled.Command.ShouldNotBeNull();
        backfilled.Command!.SetpointKw.ShouldBe(-10f);
        result.AchievedKw.ShouldBe(10f);
        result.ShortfallKw.ShouldBe(0f);
    }

    [Fact]
    public void A_device_never_needed_to_meet_the_target_never_appears_in_the_outcomes()
    {
        (DeviceRegistry registry, FleetState fleet) = BuildFleet(
        [
            (Device(1, maxDischargeKw: 50f), 0.8f),
            (Device(2, maxDischargeKw: 50f), 0.8f),
        ]);
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        DispatchTargetResult result = dispatcher.DispatchTarget([1, 2], targetKw: 10f, 0, 60);

        result.Outcomes.Count.ShouldBe(1, "the second device was never needed and must not be touched");
    }

    [Fact]
    public void A_device_never_reported_is_not_a_candidate()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { Device(1), Device(2, maxDischargeKw: 10f) } });
        FleetState fleet = new(registry);
        fleet.Record(new DeviceReading { DeviceId = 2, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });
        Dispatcher dispatcher = new(registry, fleet, new EventHistory());

        DispatchTargetResult result = dispatcher.DispatchTarget([1, 2], targetKw: 5f, 0, 60);

        result.Outcomes.ShouldNotContain(o => o.DeviceId == 1);
    }
}
