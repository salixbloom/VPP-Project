using Contracts.V1;
using Shouldly;
using Vpp.Dispatch;
using Vpp.Fleet;
using Xunit;

namespace Vpp.Dispatch.Tests;

[Trait("Category", "Unit")]
public sealed class EnrollmentValidatorTests
{
    private static DeviceInfo Device(
        uint deviceId = 1,
        bool enrolled = true,
        float maxChargeKw = 5f,
        float maxDischargeKw = 5f,
        double capacityKwh = 10,
        float reserveFloorFraction = 0.2f,
        uint maxEventsPerDay = 0,
        uint maxEventDurationSeconds = 0) =>
        new()
        {
            DeviceId = deviceId,
            Enrolled = enrolled,
            MaxChargeKw = maxChargeKw,
            MaxDischargeKw = maxDischargeKw,
            CapacityKwh = capacityKwh,
            ReserveFloorFraction = reserveFloorFraction,
            MaxEventsPerDay = maxEventsPerDay,
            MaxEventDurationSeconds = maxEventDurationSeconds,
        };

    private static DeviceSnapshot Snapshot(float soc) =>
        new(DeviceId: 1, LastSimTimeSeconds: 0, LastPowerKw: 0, LastStateOfChargeFraction: soc,
            LastTemperatureC: 20, Confidence: 1, AvailableDischargeKw: 0, AvailableChargeKw: 0);

    [Fact]
    public void A_well_formed_request_within_every_term_is_allowed()
    {
        EnrollmentValidator.Validate(
            Device(), Snapshot(0.8f), new EventHistory(), setpointKw: -2f, startTimeSeconds: 0, durationSeconds: 900)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void An_unknown_device_is_denied()
    {
        EnrollmentValidator.Validate(null, null, new EventHistory(), 1f, 0, 60)
            .ShouldBe(DenialReason.UnknownDevice);
    }

    [Fact]
    public void An_unenrolled_device_is_denied()
    {
        EnrollmentValidator.Validate(
            Device(enrolled: false), Snapshot(0.8f), new EventHistory(), 1f, 0, 60)
            .ShouldBe(DenialReason.NotEnrolled);
    }

    [Fact]
    public void A_device_known_opted_out_is_denied_even_though_every_other_term_is_satisfied()
    {
        EventHistory history = new();
        history.RecordOptOut(deviceId: 1, simTimeSeconds: 0);

        EnrollmentValidator.Validate(Device(), Snapshot(0.8f), history, 1f, 100, 60)
            .ShouldBe(DenialReason.KnownOptedOut);
    }

    /// <summary>PLAN-phase2.md 2.7 (decision 0059): a utility safety/reliability veto outranks
    /// every enrollment term - a well-formed, fully-enrolled request is still refused.</summary>
    [Fact]
    public void A_circuit_known_constrained_is_denied_even_though_every_enrollment_term_is_satisfied()
    {
        EnrollmentValidator.Validate(
            Device(), Snapshot(0.8f), new EventHistory(), -2f, 0, 900, circuitConstrained: true)
            .ShouldBe(DenialReason.CircuitConstrained);
    }

    [Fact]
    public void Circuit_constrained_defaults_to_false_so_every_pre_existing_call_site_is_unaffected()
    {
        EnrollmentValidator.Validate(Device(), Snapshot(0.8f), new EventHistory(), -2f, 0, 900)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void An_unconstrained_circuit_is_not_denied_on_that_ground()
    {
        EnrollmentValidator.Validate(
            Device(), Snapshot(0.8f), new EventHistory(), -2f, 0, 900, circuitConstrained: false)
            .ShouldBe(DenialReason.None);
    }

    [Theory]
    [InlineData(5.01f)]   // charge: just over MaxChargeKw
    [InlineData(-5.01f)]  // discharge: just over MaxDischargeKw (magnitude)
    public void A_setpoint_over_nameplate_in_either_direction_is_denied(float setpointKw)
    {
        EnrollmentValidator.Validate(Device(maxChargeKw: 5f, maxDischargeKw: 5f), Snapshot(0.8f),
            new EventHistory(), setpointKw, 0, 60)
            .ShouldBe(DenialReason.ExceedsNameplate);
    }

    [Theory]
    [InlineData(5f)]
    [InlineData(-5f)]
    public void A_setpoint_exactly_at_nameplate_is_allowed(float setpointKw)
    {
        EnrollmentValidator.Validate(Device(maxChargeKw: 5f, maxDischargeKw: 5f), Snapshot(0.8f),
            new EventHistory(), setpointKw, 0, 60)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void Charging_is_never_denied_for_the_reserve_floor()
    {
        // SoC already at 0 and the device is being asked to charge (positive setpoint) - there is
        // no "maximum SoC" ground to deny on.
        EnrollmentValidator.Validate(
            Device(reserveFloorFraction: 0.5f), Snapshot(0f), new EventHistory(), setpointKw: 5f, 0, 60)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void A_discharge_that_would_cross_the_reserve_floor_is_denied()
    {
        // 10 kWh capacity, 0.3 reserve floor, starting at 0.4 SoC = 1 kWh of headroom above the
        // floor. Discharging 2 kW for 1800 s (0.5 h) draws 1 kWh, landing exactly on the floor -
        // draw a little more to cross it.
        DeviceInfo device = Device(capacityKwh: 10, reserveFloorFraction: 0.3f, maxDischargeKw: 5f);

        EnrollmentValidator.Validate(device, Snapshot(0.4f), new EventHistory(), setpointKw: -2.1f, 0, 1800)
            .ShouldBe(DenialReason.BelowReserveFloor);
    }

    [Fact]
    public void A_discharge_that_lands_exactly_on_the_reserve_floor_is_allowed()
    {
        DeviceInfo device = Device(capacityKwh: 10, reserveFloorFraction: 0.3f, maxDischargeKw: 5f);

        EnrollmentValidator.Validate(device, Snapshot(0.4f), new EventHistory(), setpointKw: -2f, 0, 1800)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void A_zero_reserve_floor_check_without_a_fleet_snapshot_does_not_throw_and_is_allowed()
    {
        // No live reading yet for this device - the reserve-floor check simply cannot run, and
        // must not crash the validator for every other device in a batch because one is unknown.
        EnrollmentValidator.Validate(Device(), fleetSnapshot: null, new EventHistory(), -2f, 0, 60)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void Zero_max_event_duration_means_unlimited()
    {
        EnrollmentValidator.Validate(
            Device(maxEventDurationSeconds: 0), Snapshot(0.8f), new EventHistory(), 1f, 0, 1_000_000)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void A_duration_over_the_configured_maximum_is_denied()
    {
        EnrollmentValidator.Validate(
            Device(maxEventDurationSeconds: 900), Snapshot(0.8f), new EventHistory(), 1f, 0, 901)
            .ShouldBe(DenialReason.ExceedsMaxEventDuration);
    }

    [Fact]
    public void A_duration_at_the_configured_maximum_is_allowed()
    {
        EnrollmentValidator.Validate(
            Device(maxEventDurationSeconds: 900), Snapshot(0.8f), new EventHistory(), 1f, 0, 900)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void Zero_max_events_per_day_means_unlimited()
    {
        EventHistory history = new();
        for (int i = 0; i < 50; i++)
        {
            history.RecordIssued(deviceId: 1, startTimeSeconds: i * 10, durationSeconds: 1);
        }

        EnrollmentValidator.Validate(Device(maxEventsPerDay: 0), Snapshot(0.8f), history, 1f, 0, 60)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void Reaching_the_daily_event_limit_denies_the_next_one_on_the_same_day()
    {
        EventHistory history = new();
        history.RecordIssued(deviceId: 1, startTimeSeconds: 0, durationSeconds: 60);
        history.RecordIssued(deviceId: 1, startTimeSeconds: 3600, durationSeconds: 60);

        EnrollmentValidator.Validate(Device(maxEventsPerDay: 2), Snapshot(0.8f), history, 1f, 7200, 60)
            .ShouldBe(DenialReason.ExceedsMaxEventsPerDay);
    }

    [Fact]
    public void The_daily_event_limit_resets_on_the_next_day()
    {
        EventHistory history = new();
        history.RecordIssued(deviceId: 1, startTimeSeconds: 0, durationSeconds: 60);
        history.RecordIssued(deviceId: 1, startTimeSeconds: 3600, durationSeconds: 60);

        // 86,400 s later: a new day, so the limit of 2 has not been reached yet today.
        EnrollmentValidator.Validate(Device(maxEventsPerDay: 2), Snapshot(0.8f), history, 1f, 86_400, 60)
            .ShouldBe(DenialReason.None);
    }

    [Fact]
    public void Validating_with_a_null_history_throws()
    {
        Should.Throw<ArgumentNullException>(
            () => EnrollmentValidator.Validate(Device(), Snapshot(0.8f), null!, 1f, 0, 60));
    }
}
