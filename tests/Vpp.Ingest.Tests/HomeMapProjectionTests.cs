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
                new HomeInfo { HomeId = 11, CircuitId = 1 },
                new HomeInfo { HomeId = 12, CircuitId = 2 },
            },
            Devices =
            {
                new DeviceInfo { DeviceId = 1, HomeId = 11, Kind = DeviceKind.Battery, Enrolled = true, MaxDischargeKw = 6 },
                new DeviceInfo { DeviceId = 2, HomeId = 11, Kind = DeviceKind.SolarPv },
            },
        });
        FleetState fleet = new(registry);
        fleet.Record(new DeviceReading { DeviceId = 1, SimTimeSeconds = 600, PowerKw = 3, UnderDispatch = true });
        fleet.Record(new DeviceReading { DeviceId = 2, SimTimeSeconds = 600, PowerKw = -1 });
        PowerMixResponse mix = HomeMapProjection.Mix(registry, fleet, 600);
        mix.Kinds.ShouldBe([new PowerMixRow("Battery", 3, 0, 1, 1, UnderDispatch: 1, Enrolled: 1), new PowerMixRow("SolarPv", 0, 1, 1, 1)]);
        HomeMapProjection.Mix(registry, fleet, 600, 2).Kinds.ShouldBeEmpty();
        HomeMapProjection.Mix(registry, fleet, 599).Kinds.ShouldAllBe(row => row.Reporting == 0 && row.DrawKw == 0);

        HomeMapState meters = new();
        CircuitConstraintTracker constraints = new();
        constraints.Record(new GridConstraint { CircuitId = 2, Constrained = true });

        HomeMapResponse first = HomeMapProjection.Build(registry, fleet, meters, constraints, RulesProfile.RtoBaaja2108, 600);
        first.Homes.Select(home => home.HomeId).ShouldBe([11u, 12u]);
        first.Homes[0].NetLoadKw.ShouldBe(2f);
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
        HomeMapProjection.Describe(11, registry, fleet, meters, constraints, RulesProfile.RtoBaaja2108, 599)!
            .Devices[0].Reading.ShouldBeNull();
        HomeMapProjection.Describe(99, registry, fleet, meters, constraints, RulesProfile.RtoBaaja2108, 600)
            .ShouldBeNull();
    }
}
