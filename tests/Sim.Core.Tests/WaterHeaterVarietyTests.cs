using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Devices;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>No two homes' water heaters are quite alike, so they do not all run at once (decision 0097).</summary>
public sealed class WaterHeaterVarietyTests
{
    private const int Homes = 400;

    [Fact]
    [Trait("Category", "Statistical")]
    public void Most_heaters_are_never_on_at_the_same_time()
    {
        SimState state = Town();
        ReferenceEngine engine = new(state, seed: 1);
        DeviceState heaters = state.Devices.ToArray().Single();
        HashSet<int> used = [];
        int most = 0;
        for (int second = 1; second <= 86_400; second++)
        {
            engine.Step();
            if (second % 60 == 0)
            {
                int[] on = [.. Enumerable.Range(0, Homes).Where(home => heaters.PowerKw[home] > 0)];
                used.UnionWith(on);
                most = Math.Max(most, on.Length);
            }
        }

        // Identical tanks that start full put 99% on in the same minute.
        most.ShouldBeLessThan(Homes / 2);
        used.Count.ShouldBeGreaterThan(Homes * 9 / 10, "the heaters still have to do their work");
    }

    [Fact]
    [Trait("Category", "Statistical")]
    public void Settings_and_losses_fill_their_ranges_and_average_the_middle()
    {
        DeviceTable table = Town().City.Devices.Single();
        WaterHeaterSpec[] specs = [.. Enumerable.Range(0, Homes).Select(home => DeviceSpecs.WaterHeater(table, home, 1, (uint)home + 1))];

        double[] fahrenheit = [.. specs.Select(spec => (spec.SetpointC * 1.8) + 32)];
        fahrenheit.ShouldAllBe(setting => setting >= 119.99 && setting <= 140.01);
        fahrenheit.Average().ShouldBe(130, 1.5);
        (fahrenheit.Max() - fahrenheit.Min()).ShouldBeGreaterThan(18);
        double nominal = WaterHeaterSpec.Resistance.StandbyLossWPerK;
        specs.ShouldAllBe(spec => spec.StandbyLossWPerK >= nominal * 0.649 && spec.StandbyLossWPerK <= nominal * 1.351);
        specs.Average(spec => (double)spec.StandbyLossWPerK).ShouldBe(nominal, nominal * 0.05);
        foreach (WaterHeaterSpec spec in specs)
        {
            spec.Validate();
        }

        DeviceSpecs.WaterHeater(table, 7, 1, 8).ShouldBe(specs[7], "the same home always gets the same heater");
        DeviceSpecs.WaterHeater(table, 7, 2, 8).ShouldNotBe(specs[7], "another seed is another city");
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Tanks_start_anywhere_between_turning_on_and_full()
    {
        SimState state = Town();
        new ReferenceEngine(state, seed: 1).Step();
        DeviceTable table = state.City.Devices.Single();
        DeviceState heaters = state.Devices.ToArray().Single();

        double[] shares = [.. Enumerable.Range(0, Homes).Select(home =>
        {
            WaterHeaterSpec spec = DeviceSpecs.WaterHeater(table, home, 1, state.City.HomeIds[home]);
            return (spec.SetpointC - heaters.TemperatureC[home]) / spec.DeadbandC;
        })];

        shares.ShouldAllBe(share => share > -0.01 && share < 1.01);
        shares.Average().ShouldBe(0.5, 0.05);
        shares.Count(share => share < 0.1).ShouldBeInRange(Homes / 20, Homes * 3 / 20);
        heaters.PowerKw.ToArray().Count(kw => kw > 0).ShouldBeLessThan(Homes / 50, "the day must not begin with a surge");
    }

    [Theory]
    [Trait("Category", "Analytical")]
    [InlineData(0.65f, 0.92)]
    [InlineData(1f, 0.89)]
    [InlineData(1.35f, 0.86)]
    public void Loss_range_matches_heaters_rated_from_86_to_92_percent(float share, double energyFactor)
    {
        // The federal rating test: 41,094 Btu drawn in a day from a tank 67.5 °F warmer than the room. What goes in
        // is that heat plus the loss over the hours the element is off, at 98% recovery.
        const double DrawnBtu = 41_094, GapF = 67.5, Recovery = 0.98, InputBtuPerHour = 4.5 * 3412.14;
        double lossBtuPerHourF = ((1 / energyFactor) - (1 / Recovery)) / (GapF * ((24 / DrawnBtu) - (1 / (Recovery * InputBtuPerHour))));
        (WaterHeaterSpec.Resistance.StandbyLossWPerK * share).ShouldBe((float)(lossBtuPerHourF * 0.5275), 0.08f);
    }

    private static SimState Town() => new(new TestCityBuilder().WithTransformer(0, Homes)
        .WithDevice(DeviceKind.WaterHeater, Enumerable.Range(0, Homes)).Build());
}
