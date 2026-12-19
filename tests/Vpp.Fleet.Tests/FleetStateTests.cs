using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Xunit;

namespace Vpp.Fleet.Tests;

[Trait("Category", "Unit")]
public sealed class FleetStateTests
{
    private static DeviceReading Reading(
        uint deviceId, long simTime, float powerKw = 1f, float soc = 0.5f, float temperatureC = 20f) =>
        new()
        {
            DeviceId = deviceId,
            SimTimeSeconds = simTime,
            PowerKw = powerKw,
            StateOfChargeFraction = soc,
            TemperatureC = temperatureC,
        };

    private static DeviceInfo Info(
        uint deviceId, DeviceKind kind, float maxCharge = 5f, float maxDischarge = 5f) =>
        new()
        {
            DeviceId = deviceId,
            Kind = kind,
            MaxChargeKw = maxCharge,
            MaxDischargeKw = maxDischarge,
        };

    [Fact]
    public void An_unseen_device_has_no_snapshot()
    {
        FleetState state = new(new DeviceRegistry());

        state.Snapshot(deviceId: 1, nowSimTimeSeconds: 100).ShouldBeNull();
        state.AllSnapshots(nowSimTimeSeconds: 100).ShouldBeEmpty();
    }

    [Fact]
    public void A_fresh_reading_has_full_confidence()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { Info(1, DeviceKind.Battery) } });
        FleetState state = new(registry);

        state.Record(Reading(1, simTime: 100, powerKw: 3f, soc: 0.6f));

        DeviceSnapshot? snapshot = state.Snapshot(1, nowSimTimeSeconds: 100);
        snapshot.ShouldNotBeNull();
        snapshot.Confidence.ShouldBe(1f);
        snapshot.LastPowerKw.ShouldBe(3f);
        snapshot.LastStateOfChargeFraction.ShouldBe(0.6f);
        snapshot.LastSimTimeSeconds.ShouldBe(100);
    }

    [Theory]
    [InlineData(DeviceKind.Battery, 300f)]
    [InlineData(DeviceKind.EvCharger, 180f)]
    [InlineData(DeviceKind.SolarPv, 180f)]
    [InlineData(DeviceKind.BaseLoad, 180f)]
    [InlineData(DeviceKind.HeatPump, 120f)]
    [InlineData(DeviceKind.WaterHeater, 120f)]
    [InlineData(DeviceKind.Unspecified, 120f)]
    public void Confidence_decays_linearly_to_zero_at_the_kind_specific_horizon(DeviceKind kind, float horizon)
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { Info(1, kind) } });
        FleetState state = new(registry);
        state.Record(Reading(1, simTime: 0));

        state.Snapshot(1, 0)!.Confidence.ShouldBe(1f);
        state.Snapshot(1, (long)(horizon / 2))!.Confidence.ShouldBe(0.5f, 0.001);
        state.Snapshot(1, (long)horizon)!.Confidence.ShouldBe(0f, 0.001);

        // Past the horizon it stays at zero rather than going negative - "stale", not "impossible".
        state.Snapshot(1, (long)(horizon * 10))!.Confidence.ShouldBe(0f);
    }

    [Fact]
    public void A_new_reading_resets_confidence_to_full_however_stale_it_had_become()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { Info(1, DeviceKind.HeatPump) } }); // 120 s horizon
        FleetState state = new(registry);

        state.Record(Reading(1, simTime: 0));
        state.Snapshot(1, 120)!.Confidence.ShouldBe(0f);

        state.Record(Reading(1, simTime: 121));
        state.Snapshot(1, 121)!.Confidence.ShouldBe(1f);
    }

    [Fact]
    public void A_device_missing_from_the_registry_decays_on_the_default_horizon_and_has_zero_availability()
    {
        FleetState state = new(new DeviceRegistry()); // empty registry
        state.Record(Reading(42, simTime: 0));

        DeviceSnapshot snapshot = state.Snapshot(42, (long)DecayPolicy.DefaultHorizonSeconds)!;
        snapshot.Confidence.ShouldBe(0f, 0.001);
        snapshot.AvailableChargeKw.ShouldBe(0f);
        snapshot.AvailableDischargeKw.ShouldBe(0f);

        // Even at full confidence, an unknown device reports zero availability - there is no
        // nameplate to weight.
        DeviceSnapshot fresh = state.Snapshot(42, 0)!;
        fresh.Confidence.ShouldBe(1f);
        fresh.AvailableDischargeKw.ShouldBe(0f);
        fresh.AvailableChargeKw.ShouldBe(0f);
    }

    [Fact]
    public void Availability_is_confidence_weighted_nameplate()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { Info(1, DeviceKind.Battery, maxCharge: 7f, maxDischarge: 5f) } });
        FleetState state = new(registry);
        state.Record(Reading(1, simTime: 0));

        // At the halfway point of the 300 s battery horizon, confidence is 0.5.
        DeviceSnapshot snapshot = state.Snapshot(1, 150)!;
        snapshot.Confidence.ShouldBe(0.5f, 0.001);
        snapshot.AvailableDischargeKw.ShouldBe(2.5f, 0.001);
        snapshot.AvailableChargeKw.ShouldBe(3.5f, 0.001);
    }

    [Fact]
    public void Seeding_behaves_like_recording_for_restart_rebuild()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { Devices = { Info(1, DeviceKind.Battery) } });
        FleetState state = new(registry);

        state.Seed(deviceId: 1, simTimeSeconds: 500, powerKw: 2f, stateOfChargeFraction: 0.7f, temperatureC: 18f);

        DeviceSnapshot snapshot = state.Snapshot(1, 500)!;
        snapshot.Confidence.ShouldBe(1f);
        snapshot.LastPowerKw.ShouldBe(2f);
        snapshot.LastStateOfChargeFraction.ShouldBe(0.7f);
        snapshot.LastTemperatureC.ShouldBe(18f);
    }

    [Fact]
    public void AllSnapshots_is_ordered_by_device_id()
    {
        DeviceRegistry registry = new();
        FleetState state = new(registry);
        state.Record(Reading(9, 0));
        state.Record(Reading(2, 0));
        state.Record(Reading(5, 0));

        state.AllSnapshots(0).Select(s => s.DeviceId).ShouldBe([2u, 5u, 9u]);
    }

    [Fact]
    public void Recording_a_null_reading_throws()
    {
        FleetState state = new(new DeviceRegistry());

        Should.Throw<ArgumentNullException>(() => state.Record(null!));
    }
}
