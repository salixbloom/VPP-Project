using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class FleetViewTests : Bunit.BunitContext
{
    [Fact]
    public void Utility_fleet_displays_eligible_batteries_and_duration_bounded_capacity()
    {
        DeviceSnapshotDto[] devices = [new(1, 300, 0, 0.8f, 20, 1, 5, 5), new(2, 300, 2, 0, 20, 1, 0, 0)];
        UtilityFleetDto utility = new("SpokaneToday", 300, [new(1, 4.5f, 5, [1])]);
        IRenderedComponent<FleetView> component = Render<FleetView>(parameters => parameters
            .Add(p => p.Devices, devices).Add(p => p.Pools, []).Add(p => p.Eligibility, []).Add(p => p.Utility, utility));

        component.Find(".readouts").TextContent.ShouldContain("Program: utility events");
        component.Markup.ShouldContain("4.5");
        component.FindAll(".readouts")[^1].TextContent.ShouldBe("Devices: 2Eligible: 1");
        component.FindAll("tr.stale").Count.ShouldBe(1);
    }

    [Fact]
    public void Empty_fleet_shows_empty_state_messages_not_empty_tables()
    {
        IRenderedComponent<FleetView> component = Render<FleetView>(parameters => parameters
            .Add(p => p.Devices, [])
            .Add(p => p.Pools, [])
            .Add(p => p.Eligibility, []));

        component.Find(".readouts").TextContent.ShouldBe("Pooled circuits: none");
        component.FindAll(".readouts")[^1].TextContent.ShouldBe("Devices: none yet");
        component.FindAll("table").Count.ShouldBe(0);
    }

    [Fact]
    public void Constrained_circuits_and_ineligible_devices_are_flagged_in_their_row_class()
    {
        PoolDto[] pools =
        [
            new PoolDto(1, [10], 2, 5.0, true, [], CircuitConstrained: true, AtRisk: false, IsPoolable: true),
            new PoolDto(2, [20], 1, 2.0, false, ["too few facilities"], CircuitConstrained: false, AtRisk: false, IsPoolable: false),
        ];
        DeviceSnapshotDto[] devices =
        [
            new DeviceSnapshotDto(10, 100, -3.5f, 0.6f, 20f, 0.9f, 5f, 5f),
            new DeviceSnapshotDto(20, 100, 1.2f, 0.4f, 21f, 0.8f, 3f, 3f),
        ];
        EligibilityResultDto[] eligibility = [new EligibilityResultDto(10, IsEligible: true, [])];

        IRenderedComponent<FleetView> component = Render<FleetView>(parameters => parameters
            .Add(p => p.Devices, devices)
            .Add(p => p.Pools, pools)
            .Add(p => p.Eligibility, eligibility));

        component.Find("tr.constrained").ShouldNotBeNull();
        component.Find("tr.stale").ShouldNotBeNull();
        component.FindAll("tr.constrained").Count.ShouldBe(1);
        component.FindAll("tr.stale").Count.ShouldBe(1);
    }
}
