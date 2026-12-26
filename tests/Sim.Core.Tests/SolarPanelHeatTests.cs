using CsCheck;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Devices;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>Solar panels heating up in the sun (decision 0095).</summary>
public sealed class SolarPanelHeatTests
{
    private static readonly Gen<float> OutdoorC = Gen.Float[-30f, 45f];
    private static readonly Gen<float> Irradiance = Gen.Float[0f, 1200f];

    [Fact]
    [Trait("Category", "Analytical")]
    public void A_panel_closes_all_but_one_over_e_of_the_gap_in_one_time_constant()
    {
        float steady = SolarPanelHeat.SteadyC(40f, 900f);
        steady.ShouldBe(84.55f, 0.01f);

        float panel = 40f;
        for (int second = 0; second < SolarPanelHeat.TimeConstantSeconds; second++)
        {
            panel = SolarPanelHeat.Advance(panel, 40f, 900f, 1);
        }

        (steady - panel).ShouldBe((steady - 40f) / MathF.E, 0.05f);
        SolarPanelHeat.Advance(40f, 40f, 900f, (int)SolarPanelHeat.TimeConstantSeconds).ShouldBe(panel, 0.05f);
    }

    [Fact]
    [Trait("Category", "Analytical")]
    public void Output_falls_with_heat_from_the_rated_temperature()
    {
        const float Sun = 800f;
        float rated = SolarPv.Output(SolarPvSpec.Typical, Sun).PowerKw;

        SolarPv.Output(SolarPvSpec.Typical, Sun, panelC: 25f).PowerKw.ShouldBe(rated);
        SolarPv.Output(SolarPvSpec.Typical, Sun, panelC: 85f).PowerKw.ShouldBe(rated * (1 - (60 * 0.0047f)), 0.001f);
        SolarPv.Output(SolarPvSpec.Typical, Sun, panelC: 5f).PowerKw.ShouldBeLessThan(rated);
        SolarPv.Output(SolarPvSpec.Typical, Sun, panelC: 1000f).PowerKw.ShouldBe(0f);
    }

    [Fact]
    [Trait("Category", "Property")]
    public void A_panel_moves_toward_its_steady_temperature_and_never_past_it()
    {
        Gen.Select(Gen.Float[-30f, 100f], OutdoorC, Irradiance, Gen.Int[1, 3600]).Sample((panel, outdoor, sun, seconds) =>
        {
            float steady = SolarPanelHeat.SteadyC(outdoor, sun);
            float next = SolarPanelHeat.Advance(panel, outdoor, sun, seconds);
            const float Rounding = 1e-4f;
            return next >= Math.Min(panel, steady) - Rounding && next <= Math.Max(panel, steady) + Rounding;
        });
    }

    /// <summary>Heat kept equals heat gained from the sun less heat lost to the air, per unit of heat capacity.</summary>
    [Fact]
    [Trait("Category", "Conservation")]
    public void Heat_kept_is_heat_gained_less_heat_lost()
    {
        const float Outdoor = 35f;
        double kept = 0, gained = 0, lost = 0;
        float panel = Outdoor;
        for (int second = 0; second < 7200; second++)
        {
            float sun = 900f * MathF.Sin(MathF.PI * second / 7200f);
            float next = SolarPanelHeat.Advance(panel, Outdoor, sun, 1);
            kept += (double)next - panel;
            gained += SolarPanelHeat.RiseCPerWPerM2 * (double)sun / SolarPanelHeat.TimeConstantSeconds;
            lost += (((panel + (double)next) / 2) - Outdoor) / SolarPanelHeat.TimeConstantSeconds;
            panel = next;
        }

        gained.ShouldBeGreaterThan(100);
        kept.ShouldBe(gained - lost, gained * 0.001);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [Trait("Category", "Equivalence")]
    public void Both_engines_heat_panels_identically(int threads)
    {
        City city = SunnyCity();
        SimState expected = new(city) { OutdoorC = 40f, IrradianceWPerM2 = 900f };
        SimState actual = new(city) { OutdoorC = 40f, IrradianceWPerM2 = 900f };
        new ReferenceEngine(expected, maxDegreeOfParallelism: 1, solarPanelsHeat: true).Run(1800);
        new EventDrivenEngine(actual, maxDegreeOfParallelism: threads, solarPanelsHeat: true).AdvanceTo(1800);

        actual.Devices[0].TemperatureC.ToArray().ShouldBe(expected.Devices[0].TemperatureC.ToArray());
        actual.Devices[0].PowerKw.ToArray().ShouldBe(expected.Devices[0].PowerKw.ToArray());
        expected.Devices[0].TemperatureC[0].ShouldBeInRange(75f, 84.55f);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Panels_start_at_air_temperature_and_stay_unheated_when_the_model_is_off()
    {
        SimState heated = new(SunnyCity()) { OutdoorC = -5f };
        new ReferenceEngine(heated, solarPanelsHeat: true).Step();
        heated.Devices[0].TemperatureC[0].ShouldBe(-5f, 0.001f);

        SimState off = new(SunnyCity()) { OutdoorC = 40f, IrradianceWPerM2 = 900f };
        ReferenceEngine engine = new(off);
        engine.Step();
        float first = off.Devices[0].PowerKw[0];
        engine.Run(1800);
        off.Devices[0].PowerKw[0].ShouldBe(first);
        off.Devices[0].TemperatureC[0].ShouldBe(0f);
    }

    private static City SunnyCity() =>
        new TestCityBuilder().WithTransformer(0, 2).WithDevice(DeviceKind.SolarPv, [0, 1]).Build();
}
