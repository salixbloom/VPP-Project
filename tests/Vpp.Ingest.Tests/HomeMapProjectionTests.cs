using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Vpp.Rules;
using Xunit;

namespace Vpp.Ingest.Tests;

[Trait("Category", "Unit")]
public sealed class HomeMapProjectionTests
{
    [Fact]
    public void Registered_homes_have_one_point_even_with_many_or_no_reporting_devices()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            RunId = 1,
            Homes =
            {
                new HomeInfo { HomeId = 11, CircuitId = 1, MapX = 0f, MapY = 0.5f },
                new HomeInfo { HomeId = 12, CircuitId = 2 },
            },
            Devices =
            {
                new DeviceInfo { DeviceId = 1, HomeId = 11, Kind = DeviceKind.Battery, Enrolled = true, MaxDischargeKw = 6, CapacityKwh = 10 },
                new DeviceInfo { DeviceId = 2, HomeId = 11, Kind = DeviceKind.SolarPv },
            },
        });
        FleetState fleet = new(registry);
        fleet.Record(new DeviceReading { DeviceId = 1, SimTimeSeconds = 600, PowerKw = 3, UnderDispatch = true, StateOfChargeFraction = 0.5f });
        fleet.Record(new DeviceReading { DeviceId = 2, SimTimeSeconds = 600, PowerKw = -1 });
        CircuitConstraintTracker constraints = new();
        PowerMixResponse mix = HomeMapProjection.Mix(registry, fleet, constraints, 600);
        mix.Kinds.ShouldBe([new PowerMixRow("Battery", 3, 0, 1, 1, UnderDispatch: 1, Enrolled: 1, VppDrawKw: 3), new PowerMixRow("SolarPv", 0, 1, 1, 1)]);
        HomeMapProjection.Mix(registry, fleet, constraints, 600, 2).Kinds.ShouldBeEmpty();
        // A reading can arrive just before the clock message for its own second. It is still live.
        HomeMapProjection.Mix(registry, fleet, constraints, 590).Kinds.ShouldAllBe(row => row.Reporting == 1);
        HomeMapProjection.Mix(registry, fleet, constraints, 500).Kinds.ShouldAllBe(row => row.Reporting == 0 && row.DrawKw == 0);

        HomeMapState meters = new();
        mix.EnrolledStoredKwh.ShouldBe(5);
        mix.EnrolledCapacityKwh.ShouldBe(10);
        mix.ConstrainedCircuits.ShouldBeEmpty();
        constraints.Record(new GridConstraint { CircuitId = 2, Constrained = true });
        HomeMapProjection.Mix(registry, fleet, constraints, 600).ConstrainedCircuits.ShouldBe([2u]);
        HomeMapProjection.Mix(registry, fleet, constraints, 600, 1).ConstrainedCircuits.ShouldBeEmpty();

        HomeMapResponse first = HomeMapProjection.Build(registry, fleet, meters, constraints, RulesProfile.RtoBaaja2108, 600);
        first.Homes.Select(home => home.HomeId).ShouldBe([11u, 12u]);
        first.Homes[0].NetLoadKw.ShouldBe(2f);
        (first.Homes[0].MapX, first.Homes[0].MapY).ShouldBe((0f, 0.5f));
        (first.Homes[1].MapX, first.Homes[1].MapY).ShouldBe((null, null));
        first.Homes[0].UnderDispatch.ShouldBeTrue();
        first.Homes[0].Measured.ShouldBeFalse();
        first.Homes[1].NetLoadKw.ShouldBeNull();
        first.Homes[1].CircuitConstrained.ShouldBeTrue();

        meters.Record(new MeterInterval
        {
            HomeId = 11,
            IntervalStartSeconds = 300,
            IntervalDurationSeconds = 300,
            ImportKwh = 1,
            ExportKwh = 0.25
        });
        meters.Record(new MeterInterval
        {
            HomeId = 11,
            IntervalStartSeconds = 0,
            IntervalDurationSeconds = 300,
            ImportKwh = 2
        });
        HomeMapRow measured = HomeMapProjection.Build(registry, fleet, meters, constraints, RulesProfile.RtoBaaja2108, 600).Homes[0];
        measured.Measured.ShouldBeTrue();
        measured.NetLoadKw.ShouldBe(9f);
        measured.LiveKw.ShouldBe(2f);
        HomeMapProjection.Build(registry, fleet, meters, constraints, RulesProfile.RtoBaaja2108, 600, 2)
            .Homes.Select(home => home.HomeId).ShouldBe([12u]);
        HomeDetailResponse detail = HomeMapProjection.Describe(11, registry, fleet, meters, constraints,
            RulesProfile.RtoBaaja2108, 600)!;
        detail.Home.ShouldBe(measured);
        detail.MeterEndSeconds.ShouldBe(600);
        detail.Devices.Select(device => device.DeviceId).ShouldBe([1u, 2u]);
        detail.Devices[0].Reading!.UnderDispatch.ShouldBeTrue();
        HomeMapProjection.Describe(11, registry, fleet, meters, constraints, RulesProfile.RtoBaaja2108, 500)!
            .Devices[0].Reading.ShouldBeNull();
        HomeMapProjection.Describe(99, registry, fleet, meters, constraints, RulesProfile.RtoBaaja2108, 600)
            .ShouldBeNull();
    }
}
