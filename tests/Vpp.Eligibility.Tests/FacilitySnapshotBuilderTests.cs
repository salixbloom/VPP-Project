using Contracts.V1;
using Shouldly;
using Vpp.Eligibility;
using Vpp.Fleet;
using Vpp.Rules;
using Xunit;

namespace Vpp.Eligibility.Tests;

[Trait("Category", "Unit")]
public sealed class FacilitySnapshotBuilderTests
{
    private static DeviceInfo Device(
        uint deviceId = 1,
        DeviceKind kind = DeviceKind.Battery,
        bool enrolled = true,
        float maxDischargeKw = 5f) =>
        new()
        {
            DeviceId = deviceId,
            Kind = kind,
            Enrolled = enrolled,
            MaxChargeKw = maxDischargeKw,
            MaxDischargeKw = maxDischargeKw,
        };

    private static DeviceSnapshot Snapshot(
        uint deviceId = 1, float confidence = 1f, float availableDischargeKw = 5f) =>
        new(deviceId, LastSimTimeSeconds: 0, LastPowerKw: 0, LastStateOfChargeFraction: 0,
            LastTemperatureC: 20, Confidence: confidence, AvailableDischargeKw: availableDischargeKw,
            AvailableChargeKw: 0);

    [Fact]
    public void Missing_registry_entry_yields_no_snapshot()
    {
        FacilitySnapshotBuilder.Build(null, Snapshot()).ShouldBeNull();
    }

    [Fact]
    public void A_device_never_recorded_yields_no_snapshot()
    {
        FacilitySnapshotBuilder.Build(Device(), null).ShouldBeNull();
    }

    [Fact]
    public void Rated_and_deliverable_capacity_come_from_the_discharge_direction()
    {
        FacilitySnapshot? result = FacilitySnapshotBuilder.Build(
            Device(maxDischargeKw: 7f), Snapshot(availableDischargeKw: 4f));

        result.ShouldNotBeNull();
        result.Value.RatedKw.ShouldBe(7.0);
        result.Value.DeliverableKw.ShouldBe(4.0);
    }

    [Fact]
    public void Enrolled_is_read_straight_from_the_registry()
    {
        FacilitySnapshotBuilder.Build(Device(enrolled: false), Snapshot())!.Value.Enrolled
            .ShouldBeFalse();
        FacilitySnapshotBuilder.Build(Device(enrolled: true), Snapshot())!.Value.Enrolled
            .ShouldBeTrue();
    }

    [Theory]
    [InlineData(DeviceKind.Battery, true)]
    [InlineData(DeviceKind.EvCharger, false)]
    [InlineData(DeviceKind.HeatPump, false)]
    [InlineData(DeviceKind.WaterHeater, false)]
    [InlineData(DeviceKind.SolarPv, false)]
    [InlineData(DeviceKind.BaseLoad, false)]
    public void Only_battery_is_dispatchable_today(DeviceKind kind, bool expected)
    {
        // Decision 0056: Sim.Core's DeviceCommunications only allocates a dispatch table for
        // Battery, so every other kind is reported as not dispatchable regardless of whether the
        // statute would admit it as a resource type.
        FacilitySnapshotBuilder.Build(Device(kind: kind), Snapshot())!.Value.DispatchableOnSignal
            .ShouldBe(expected, kind.ToString());
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(0.01f, true)]
    [InlineData(1f, true)]
    public void Freshness_is_confidence_being_strictly_positive(float confidence, bool expected)
    {
        FacilitySnapshotBuilder.Build(Device(), Snapshot(confidence: confidence))!.Value.ReadingIsFresh
            .ShouldBe(expected, $"confidence={confidence}");
    }

    [Fact]
    public void Behind_retail_meter_and_settlement_grade_metering_are_always_true()
    {
        FacilitySnapshot result = FacilitySnapshotBuilder.Build(Device(), Snapshot())!.Value;

        result.BehindRetailMeter.ShouldBeTrue();
        result.HasSettlementGradeMetering.ShouldBeTrue();
    }

    [Fact]
    public void Seconds_to_deliver_defaults_to_zero()
    {
        // Decision 0056: no ramp-time telemetry exists to measure this from yet.
        FacilitySnapshotBuilder.Build(Device(), Snapshot())!.Value.SecondsToDeliver.ShouldBe(0);
    }
}
