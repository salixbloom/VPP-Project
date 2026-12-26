using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class PowerFlowTests : BunitContext
{
    private static HomeDetailDto Home(params (string Kind, float? Kw, bool Dispatched)[] devices) => new(600, 1, 1,
        new HomeMapRowDto(5, 7, 1, true, false, false, false), 600,
        [.. devices.Select((device, i) => new HomeDeviceDetailDto((uint)i + 1, device.Kind, device.Kind == "Battery", 5, 5, 10,
            device.Kw is { } kw ? new DeviceSnapshotDto((uint)i + 1, 600, kw, 0.5f, 20, 1, 5, 5, device.Dispatched) : null, []))]);

    [Theory]
    [InlineData(1f, 0f, false, 1f, 0f)] // ordinary import
    [InlineData(1f, -5f, false, -4f, 0f)] // self-directed export is the grid's
    [InlineData(1f, -5f, true, 0f, -4f)] // dispatched: the VPP gets what the home did not use
    [InlineData(6f, -5f, true, 1f, 0f)] // dispatched, but all of it used at home
    [InlineData(1f, 3f, true, 1f, 3f)] // dispatched charging
    [InlineData(-3f, -2f, true, -3f, -2f)] // solar export stays the grid's
    public void Panel_balances_and_only_dispatched_exchange_is_attributed_to_the_VPP(
        float other, float battery, bool dispatched, float grid, float vpp)
    {
        HomePowerFlow flow = HomePowerFlow.From(Home((other < 0 ? "SolarPv" : "BaseLoad", other, false), ("Battery", battery, dispatched)));

        flow.Grid.IntoPanelKw.ShouldBe(grid);
        flow.Vpp.IntoPanelKw.ShouldBe(vpp);
        (flow.Grid.IntoPanelKw + flow.Vpp.IntoPanelKw + flow.Devices.Sum(device => device.IntoPanelKw)).ShouldBe(0f);
    }

    [Theory]
    [InlineData(new double[] { 1, 1, 1 })]
    [InlineData(new[] { 0.004, 99.2, 0.3, 7 })]
    [InlineData(new[] { 12.5, 12.5, 12.5, 12.5, 50 })]
    public void Shares_always_add_up_to_one_hundred(double[] values) =>
        PowerKinds.Percentages(values).Sum().ShouldBe(100);

    [Fact]
    public void Nothing_in_use_has_no_shares() => PowerKinds.Percentages([0, 0]).ShouldBe([0, 0]);

    [Fact]
    public void Diagram_moves_dots_toward_the_panel_for_sources_and_away_for_loads()
    {
        IRenderedComponent<HomeFlowDiagram> diagram = Render<HomeFlowDiagram>(parameters => parameters
            .Add(p => p.Detail, Home(("BaseLoad", 2, false), ("SolarPv", -1, false), ("HeatPump", null, false), ("EvCharger", 0, false))));

        diagram.Find("[data-kind=Grid] .dots").ClassList.ShouldNotContain("reverse");
        diagram.Find("[data-kind=SolarPv] .dots").ClassList.ShouldNotContain("reverse");
        diagram.Find("[data-kind=BaseLoad] .dots").ClassList.ShouldContain("reverse");
        diagram.FindAll("[data-kind=HeatPump] .dots, [data-kind=EvCharger] .dots, [data-kind=Vpp] .dots").ShouldBeEmpty();
        diagram.Find("[data-kind=HeatPump]").TextContent.ShouldContain("No reading");
        diagram.Find("[data-kind=Vpp]").TextContent.ShouldContain("Not enrolled");
    }

    [Fact]
    public void Power_the_vpp_directs_is_counted_apart_from_batteries_acting_on_their_own()
    {
        IRenderedComponent<PowerMix> mix = Render<PowerMix>(parameters => parameters.Add(p => p.Mix, new PowerMixDto(600,
            [new PowerMixRowDto("BaseLoad", 10, 0, 9, 9), new PowerMixRowDto("Battery", 0, 7, 5, 5, VppSupplyKw: 4, UnderDispatch: 1, Enrolled: 3)])));

        string row = mix.FindAll("[data-gauge='Supplied by'] tbody tr").Single(item => item.TextContent.Contains("VPP", StringComparison.Ordinal)).TextContent;
        row.ShouldContain("4.00");
        row.ShouldContain("40%");
        string readouts = mix.Find(".readouts").TextContent;
        readouts.ShouldContain("VPP output: 4.00 kW");
        readouts.ShouldContain("Active batteries: 1 of 3");
        readouts.ShouldContain("Devices connected: 100% of 14 (−0)");

        mix.Render(parameters => parameters.Add(p => p.Mix, new PowerMixDto(600,
            [new PowerMixRowDto("BaseLoad", 10, 0, 9, 9), new PowerMixRowDto("Battery", 0, 7, 5, 5, Enrolled: 3)])));
        mix.Find("[data-gauge='Supplied by'] tbody").TextContent.ShouldNotContain("VPP");
        mix.Find(".readouts").TextContent.ShouldContain("VPP output: standby");
        mix.Find(".readouts").TextContent.ShouldContain("Active batteries: 0 of 3");
    }

    [Fact]
    public void Batteries_are_labeled_by_whether_they_charge_or_discharge()
    {
        IRenderedComponent<PowerMix> mix = Render<PowerMix>(parameters => parameters.Add(p => p.Mix, new PowerMixDto(600,
            [new PowerMixRowDto("BaseLoad", 10, 0, 9, 9), new PowerMixRowDto("Battery", 2, 7, 5, 5, VppSupplyKw: 4, UnderDispatch: 1, Enrolled: 3)])));

        mix.Find("[data-gauge='Used by'] tbody").TextContent.ShouldContain("Battery charge");
        string supplied = mix.Find("[data-gauge='Supplied by'] tbody").TextContent;
        supplied.ShouldContain("Battery discharge");
        supplied.ShouldContain("VPP");
    }

    [Fact]
    public void Surplus_is_reported_as_export_and_not_as_grid_supply()
    {
        IRenderedComponent<PowerMix> mix = Render<PowerMix>(parameters => parameters.Add(p => p.Mix, new PowerMixDto(600,
            [new PowerMixRowDto("BaseLoad", 1, 0, 1, 1), new PowerMixRowDto("Battery", 0, 5, 1, 1)])));

        mix.Find("[data-gauge='Supplied by'] tbody").TextContent.ShouldNotContain("Grid");
        mix.Find(".readouts").TextContent.ShouldContain("Sent to grid: 4.00 kW");
    }

    [Fact]
    public void Breakdown_covers_consumption_and_its_supply_as_separate_gauges()
    {
        IRenderedComponent<PowerMix> mix = Render<PowerMix>(parameters => parameters.Add(p => p.Mix, new PowerMixDto(600,
        [
            new PowerMixRowDto("BaseLoad", 3, 0, 4, 4),
            new PowerMixRowDto("HeatPump", 1, 0, 2, 1),
            new PowerMixRowDto("SolarPv", 0, 1.5, 1, 1),
        ])));

        string used = mix.Find("[data-gauge='Used by'] tbody").TextContent;
        used.ShouldContain("Home base");
        used.ShouldContain("75%");
        used.ShouldContain("25%");
        used.ShouldNotContain("Solar");
        string supplied = mix.Find("[data-gauge='Supplied by'] tbody").TextContent;
        supplied.ShouldContain("Grid");
        supplied.ShouldContain("2.50");
        supplied.ShouldContain("Solar");
        supplied.ShouldContain("1.50");
        mix.Markup.ShouldNotContain("Sent to grid");
        mix.Find(".readouts").TextContent.ShouldContain("Devices connected: 85% of 7 (−1)");
    }
}
