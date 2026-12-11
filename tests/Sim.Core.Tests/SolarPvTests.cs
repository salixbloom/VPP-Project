using CsCheck;
using Shouldly;
using Sim.Core.Devices;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.4's PV property test.
/// </summary>
[Trait("Category", "Property")]
public sealed class SolarPvPropertyTests
{
    private static readonly Gen<float> DcCapacityKw = Gen.Float[0.0f, 20.0f];
    private static readonly Gen<float> InverterKw = Gen.Float[1.0f, 15.0f];
    private static readonly Gen<float> Derate = Gen.Float[0.5f, 1.0f];

    // Up to 1,200 W/m2: above standard conditions, which cloud-edge enhancement really does
    // produce, so the inverter bound is exercised rather than only the linear region.
    private static readonly Gen<float> Irradiance = Gen.Float[0.0f, 1200.0f];
    private static readonly Gen<float> Factor = Gen.Float[0.0f, 1.0f];

    /// <summary>
    /// <c>PLAN.md</c> 1.4 property: "output is never negative and never exceeds inverter rating."
    /// <para>
    /// "Never negative" is about generation magnitude. In this codebase PV power is signed negative
    /// because it exports (decision 0001), so the property is that it never <i>imports</i> - power
    /// is always less than or equal to zero - and that its magnitude never exceeds the inverter.
    /// Stating that explicitly matters: read the other way round, the test would assert the opposite
    /// of the convention and still look right.
    /// </para>
    /// </summary>
    [Fact]
    public void Output_never_imports_and_never_exceeds_the_inverter_rating()
    {
        Gen.Select(DcCapacityKw, InverterKw, Derate, Irradiance, Factor, Factor)
            .Sample((dc, inverter, derate, irradiance, smoke, snow) =>
            {
                SolarPvSpec spec = new(dc, inverter, derate);
                SolarPvResult result = SolarPv.Output(spec, irradiance, smoke, snow);

                const float Tolerance = 1e-4f;

                return result.PowerKw <= Tolerance
                    && -result.PowerKw <= inverter + Tolerance
                    && result.ClippedKw >= -Tolerance;
            });
    }

    /// <summary>
    /// Clipping must account for exactly the difference between what the panels made and what the
    /// inverter passed - otherwise "clipped" is a decorative number, and 1.13 would be comparing
    /// against it.
    /// </summary>
    [Fact]
    public void Clipping_accounts_for_the_difference_between_dc_and_ac()
    {
        Gen.Select(DcCapacityKw, InverterKw, Derate, Irradiance)
            .Sample((dc, inverter, derate, irradiance) =>
            {
                SolarPvSpec spec = new(dc, inverter, derate);
                SolarPvResult result = SolarPv.Output(spec, irradiance);

                float expectedDc = dc * (irradiance / SolarPvSpec.StandardIrradianceWPerM2) * derate;
                float reconstructed = -result.PowerKw + result.ClippedKw;

                float tolerance = 1e-3f * Math.Max(1.0f, expectedDc);
                return Math.Abs(expectedDc - reconstructed) <= tolerance;
            });
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.4's PV unit test, plus clipping and validation.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SolarPvUnitTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.4 unit: "zero output at night."
    /// </summary>
    [Fact]
    public void There_is_no_output_at_night()
    {
        SolarPvResult night = SolarPv.Output(SolarPvSpec.Typical, 0.0f);

        night.PowerKw.ShouldBe(0.0f);
        night.ClippedKw.ShouldBe(0.0f);

        // And no phantom generation from a trace that dips just above zero at dusk.
        SolarPv.Output(SolarPvSpec.Typical, 0.001f).PowerKw.ShouldBeGreaterThan(-0.001f);
    }

    [Fact]
    public void An_oversized_array_clips_at_the_inverter_rating()
    {
        SolarPvSpec spec = SolarPvSpec.Typical;
        spec.Validate();

        // Full sun: 7 kW DC x 0.84 = 5.88 kW, just under the 6 kW inverter, so no clipping yet.
        SolarPvResult clear = SolarPv.Output(spec, SolarPvSpec.StandardIrradianceWPerM2);
        (-clear.PowerKw).ShouldBe(5.88f, 0.01f);
        clear.ClippedKw.ShouldBe(0.0f, 1e-4f);

        // Cloud-edge enhancement above standard conditions: now it clips, and the clipped figure
        // must account for the surplus rather than being swallowed.
        SolarPvResult enhanced = SolarPv.Output(spec, 1150.0f);
        (-enhanced.PowerKw).ShouldBe(spec.InverterAcRatingKw, 1e-4f);
        enhanced.ClippedKw.ShouldBeGreaterThan(0.0f);

        float dc = spec.DcCapacityKw * (1150.0f / SolarPvSpec.StandardIrradianceWPerM2)
            * spec.SystemDerate;
        (enhanced.ClippedKw + spec.InverterAcRatingKw).ShouldBe(dc, 0.01f);
    }

    [Fact]
    public void Smoke_and_snow_are_separate_multiplicative_factors()
    {
        SolarPvSpec spec = SolarPvSpec.Typical;
        const float Irradiance = 800.0f;

        float clear = -SolarPv.Output(spec, Irradiance).PowerKw;
        float smoky = -SolarPv.Output(spec, Irradiance, smokeFactor: 0.5f).PowerKw;
        float snowy = -SolarPv.Output(spec, Irradiance, snowCoverFactor: 0.5f).PowerKw;
        float both = -SolarPv.Output(spec, Irradiance, 0.5f, 0.5f).PowerKw;

        // Each halves output on its own, and they compose. Kept separate because one is a
        // correlated city-wide loss and the other is per-roof, which is the distinction that
        // matters when sizing reserve - collapsing them would lose it.
        smoky.ShouldBe(clear * 0.5f, 0.01f);
        snowy.ShouldBe(clear * 0.5f, 0.01f);
        both.ShouldBe(clear * 0.25f, 0.01f);

        // Total obscuration means nothing at all, from either cause.
        SolarPv.Output(spec, Irradiance, smokeFactor: 0.0f).PowerKw.ShouldBe(0.0f);
        SolarPv.Output(spec, Irradiance, snowCoverFactor: 0.0f).PowerKw.ShouldBe(0.0f);
    }

    [Fact]
    public void Invalid_inputs_are_rejected_rather_than_clamped()
    {
        SolarPvSpec spec = SolarPvSpec.Typical;

        // A factor above 1 would create generation. Rejecting rather than clamping is deliberate:
        // clamping hides an upstream bug while still producing plausible output.
        Should.Throw<ArgumentOutOfRangeException>(() => SolarPv.Output(spec, 800.0f, 1.5f));
        Should.Throw<ArgumentOutOfRangeException>(() => SolarPv.Output(spec, 800.0f, -0.1f));
        Should.Throw<ArgumentOutOfRangeException>(
            () => SolarPv.Output(spec, 800.0f, snowCoverFactor: 1.5f));
        Should.Throw<ArgumentOutOfRangeException>(
            () => SolarPv.Output(spec, 800.0f, snowCoverFactor: -0.1f));
        Should.Throw<ArgumentOutOfRangeException>(() => SolarPv.Output(spec, -1.0f));
        Should.Throw<ArgumentNullException>(() => SolarPv.Output(null!, 800.0f));

        Should.Throw<ArgumentOutOfRangeException>(
            () => (spec with { SystemDerate = 1.5f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (spec with { SystemDerate = 0.0f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (spec with { InverterAcRatingKw = 0.0f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (spec with { DcCapacityKw = -1.0f }).Validate());

        // A zero-capacity array is legal - a home with no PV - and must produce nothing.
        SolarPvSpec none = spec with { DcCapacityKw = 0.0f };
        none.Validate();
        SolarPv.Output(none, 1000.0f).PowerKw.ShouldBe(0.0f);
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.4's PV metamorphic test.
/// </summary>
[Trait("Category", "Metamorphic")]
public sealed class SolarPvMetamorphicTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.4 metamorphic: "smoke or snow factors never increase output."
    /// </summary>
    [Theory]
    [InlineData(200.0f)]
    [InlineData(600.0f)]
    [InlineData(1000.0f)]
    public void Smoke_and_snow_never_increase_output(float irradiance)
    {
        SolarPvSpec spec = SolarPvSpec.Typical;

        float clear = -SolarPv.Output(spec, irradiance).PowerKw;

        float previousSmoke = clear;
        float previousSnow = clear;

        // Worsening conditions, so each step must be no better than the last.
        foreach (float factor in new[] { 0.9f, 0.7f, 0.5f, 0.2f, 0.0f })
        {
            float smoky = -SolarPv.Output(spec, irradiance, smokeFactor: factor).PowerKw;
            float snowy = -SolarPv.Output(spec, irradiance, snowCoverFactor: factor).PowerKw;

            smoky.ShouldBeLessThanOrEqualTo(
                previousSmoke, $"smoke factor {factor} increased output");
            snowy.ShouldBeLessThanOrEqualTo(
                previousSnow, $"snow factor {factor} increased output");

            previousSmoke = smoky;
            previousSnow = snowy;
        }

        // STRICTNESS GUARD. "Never increases" is satisfied by output that ignores the factors
        // entirely, which is how the battery's capacity test and 1.3's COP test both turned out to
        // be blind. The factors must actually bite: full obscuration gives nothing, and clear sky
        // at this irradiance gives something.
        clear.ShouldBeGreaterThan(0.0f, "the clear-sky case must generate");
        previousSmoke.ShouldBe(0.0f, "full smoke obscuration must give nothing");
        previousSnow.ShouldBe(0.0f, "full snow cover must give nothing");
    }
}
