using CsCheck;
using Shouldly;
using Sim.Core.Devices;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.4's base-load property test.
/// </summary>
[Trait("Category", "Property")]
public sealed class BaseLoadPropertyTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.4 property: "base load is never negative."
    /// <para>
    /// Non-negativity is a consequence of the design rather than a clamp: noise is a fraction
    /// strictly below 1 of the instantaneous value, so it cannot invert the sign. The floor in the
    /// code exists only for float drift. Worth stating because a negative base load would silently
    /// offset real generation inside the net-load sum, where nothing would flag it.
    /// </para>
    /// </summary>
    [Fact]
    public void Base_load_is_never_negative()
    {
        Gen<double> dailyEnergyKwh = Gen.Double[0.0, 60.0];
        Gen<int> secondOfDay = Gen.Int[0, 86_399];
        Gen<float> noiseUnit = Gen.Float[-1.0f, 1.0f];
        Gen<float> noiseFraction = Gen.Float[0.0f, 0.99f];

        Gen.Select(dailyEnergyKwh, secondOfDay, noiseUnit, noiseFraction)
            .Sample((energy, second, noise, fraction) =>
            {
                float power = BaseLoad.PowerKw(
                    BaseLoadProfile.TypicalResidential, energy, second, noise, fraction);

                return power >= 0.0f && float.IsFinite(power);
            });
    }

    /// <summary>
    /// A profile's weights must stay normalised however they arrive, because the daily energy
    /// identity depends on it.
    /// </summary>
    [Fact]
    public void Profile_weights_always_normalise_to_one()
    {
        Gen<float[]> weights = Gen.Float[0.0f, 100.0f].Array[1, 48];

        weights.Sample(raw =>
        {
            float total = 0.0f;
            foreach (float w in raw)
            {
                total += w;
            }

            if (total <= 0.0f)
            {
                // Rejected by the constructor rather than normalised, since an all-zero shape
                // carries no information.
                return true;
            }

            BaseLoadProfile profile = new(raw);

            float sum = 0.0f;
            foreach (float w in profile.Weights)
            {
                sum += w;
            }

            return Math.Abs(sum - 1.0f) <= 1e-4f;
        });
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.4's base-load statistical test.
/// </summary>
[Trait("Category", "Statistical")]
public sealed class BaseLoadStatisticalTests
{
    /// <summary>
    /// Deterministic noise source for the statistical tests. A local SplitMix64, because decision
    /// 0008 reserves the engine's generator for 1.5 and a test must not pre-empt that choice - but
    /// a statistical test still needs reproducible draws, and <c>Random</c>'s sequence is not
    /// guaranteed across .NET versions (decision 0038).
    /// </summary>
    private static float NoiseUnit(ulong index, ulong seed)
    {
        ulong z = index + seed + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;

        // Map to [-1, 1). 53 bits of mantissa is ample for a noise term.
        double unit = (z >> 11) * (1.0 / 9007199254740992.0);
        return (float)((unit * 2.0) - 1.0);
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.4 statistical: "daily energy over many homes matches the profile mean within
    /// tolerance."
    /// <para>
    /// Two things are checked, and the second is the one with teeth. First, that the <i>mean</i>
    /// over many noisy homes lands on the requested daily energy - which is what PLAN asks.
    /// Second, that a <b>single noiseless</b> home integrates to exactly that energy, because the
    /// mean of many noisy homes converging says nothing about whether the profile integrates
    /// correctly: a shape scaled by the wrong constant factor would be consistently wrong and the
    /// mean would converge neatly on the wrong number. That second check is what caught the
    /// interval-count factor being cancelled out of the power formula.
    /// </para>
    /// </summary>
    [Fact]
    public void Daily_energy_over_many_homes_matches_the_profile_mean()
    {
        BaseLoadProfile profile = BaseLoadProfile.TypicalResidential;
        const double DailyEnergyKwh = 12.0;
        const int StepSeconds = 300;
        const int StepsPerDay = 86_400 / StepSeconds;

        // --- The check with teeth: one noiseless home must integrate to exactly the energy. ---
        double exactKwh = 0.0;
        for (int step = 0; step < StepsPerDay; step++)
        {
            float power = BaseLoad.PowerKw(
                profile, DailyEnergyKwh, step * StepSeconds, noiseUnit: 0.0f);
            exactKwh += power * StepSeconds / 3600.0;
        }

        Tolerance.ShouldBeClose(
            DailyEnergyKwh,
            exactKwh,
            "noiseless daily energy must equal the requested energy",
            relative: 1e-4);

        // --- PLAN's check: the mean over many homes converges on it too. ---
        const int Homes = 400;
        double total = 0.0;

        for (int home = 0; home < Homes; home++)
        {
            double homeKwh = 0.0;
            for (int step = 0; step < StepsPerDay; step++)
            {
                float noise = NoiseUnit((ulong)step, (ulong)home * 7919UL);
                float power = BaseLoad.PowerKw(
                    profile, DailyEnergyKwh, step * StepSeconds, noise);
                homeKwh += power * StepSeconds / 3600.0;
            }

            total += homeKwh;
        }

        double mean = total / Homes;

        // The noise is zero-mean and independent per step, so a home's daily total has a standard
        // deviation far below 1% and the mean over 400 homes far below that again. 0.5% is a loose
        // bound that still fails a systematic bias, which is what this is for.
        Tolerance.ShouldBeClose(
            DailyEnergyKwh, mean, "mean daily energy over 400 homes", relative: 0.005);
    }

    /// <summary>
    /// The shape must actually be a shape. A flat profile would satisfy the energy identity above
    /// perfectly while producing none of the peaks that make a distribution network interesting,
    /// and the evening peak is the single most important feature of a residential load curve.
    /// </summary>
    [Fact]
    public void The_profile_has_a_real_evening_peak_and_overnight_trough()
    {
        BaseLoadProfile profile = BaseLoadProfile.TypicalResidential;
        profile.IntervalCount.ShouldBe(24);

        const double DailyEnergyKwh = 12.0;

        float At(int hour) => BaseLoad.PowerKw(profile, DailyEnergyKwh, hour * 3600);

        float overnight = At(3);
        float morning = At(8);
        float afternoon = At(14);
        float evening = At(19);

        evening.ShouldBeGreaterThan(overnight * 2.0f, "the evening peak should dominate");
        evening.ShouldBeGreaterThan(morning, "evening should exceed the morning rise");
        morning.ShouldBeGreaterThan(overnight);
        afternoon.ShouldBeGreaterThan(overnight);

        // And the mean over the day must still be the mean, so the peaks are redistribution rather
        // than addition.
        double meanKw = BaseLoadProfile.MeanPowerKw(DailyEnergyKwh);
        meanKw.ShouldBe(0.5, 1e-9);
        evening.ShouldBeGreaterThan((float)meanKw);
        overnight.ShouldBeLessThan((float)meanKw);
    }
}

/// <summary>
/// Base-load validation and edge cases.
/// </summary>
[Trait("Category", "Unit")]
public sealed class BaseLoadUnitTests
{
    [Fact]
    public void A_flat_profile_gives_exactly_the_mean_power()
    {
        // The clearest check that the interval-count factor is right: with every weight equal, the
        // power must be the daily mean at every instant, whatever the interval count.
        foreach (int intervals in new[] { 1, 4, 24, 96, 1440 })
        {
            float[] weights = new float[intervals];
            Array.Fill(weights, 1.0f);
            BaseLoadProfile profile = new(weights);

            float power = BaseLoad.PowerKw(profile, dailyEnergyKwh: 24.0, localSecondOfDay: 12_345);

            power.ShouldBe(1.0f, 1e-4f, $"{intervals} intervals should still give mean power");
        }
    }

    [Fact]
    public void Zero_energy_means_zero_load()
    {
        BaseLoad.PowerKw(BaseLoadProfile.TypicalResidential, 0.0, 43_200).ShouldBe(0.0f);
        BaseLoad.PowerKw(BaseLoadProfile.TypicalResidential, 0.0, 43_200, 1.0f).ShouldBe(0.0f);
    }

    [Fact]
    public void Noise_scales_the_instantaneous_value_and_is_bounded()
    {
        BaseLoadProfile profile = BaseLoadProfile.TypicalResidential;
        const double Energy = 12.0;
        const int Second = 19 * 3600;

        float bare = BaseLoad.PowerKw(profile, Energy, Second);
        float high = BaseLoad.PowerKw(profile, Energy, Second, noiseUnit: 1.0f, noiseFraction: 0.2f);
        float low = BaseLoad.PowerKw(profile, Energy, Second, noiseUnit: -1.0f, noiseFraction: 0.2f);

        high.ShouldBe(bare * 1.2f, 1e-3f);
        low.ShouldBe(bare * 0.8f, 1e-3f);

        // Zero noise fraction means the noise value is irrelevant, which is what makes the
        // noiseless integration check above well defined.
        BaseLoad.PowerKw(profile, Energy, Second, noiseUnit: 1.0f, noiseFraction: 0.0f)
            .ShouldBe(bare, 1e-6f);
    }

    [Fact]
    public void Profiles_reject_shapes_that_carry_no_information()
    {
        Should.Throw<ArgumentException>(() => new BaseLoadProfile());
        Should.Throw<ArgumentException>(() => new BaseLoadProfile(0.0f, 0.0f));
        Should.Throw<ArgumentException>(() => new BaseLoadProfile(1.0f, -1.0f));
        Should.Throw<ArgumentNullException>(() => new BaseLoadProfile(null!));

        // A single interval is legal: a genuinely flat profile.
        new BaseLoadProfile(1.0f).IntervalCount.ShouldBe(1);
    }

    [Fact]
    public void Invalid_inputs_are_rejected()
    {
        BaseLoadProfile profile = BaseLoadProfile.TypicalResidential;

        Should.Throw<ArgumentNullException>(() => BaseLoad.PowerKw(null!, 12.0, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => BaseLoad.PowerKw(profile, -1.0, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => BaseLoad.PowerKw(profile, 12.0, -1));
        Should.Throw<ArgumentOutOfRangeException>(() => BaseLoad.PowerKw(profile, 12.0, 86_400));
        Should.Throw<ArgumentOutOfRangeException>(
            () => BaseLoad.PowerKw(profile, 12.0, 0, noiseUnit: 1.5f));
        Should.Throw<ArgumentOutOfRangeException>(
            () => BaseLoad.PowerKw(profile, 12.0, 0, noiseUnit: -1.5f));

        // A noise fraction of 1 or more could drive the value negative, which is exactly the
        // property the non-negativity test relies on being impossible.
        Should.Throw<ArgumentOutOfRangeException>(
            () => BaseLoad.PowerKw(profile, 12.0, 0, 0.0f, noiseFraction: 1.0f));
        Should.Throw<ArgumentOutOfRangeException>(
            () => BaseLoad.PowerKw(profile, 12.0, 0, 0.0f, noiseFraction: -0.1f));

        Should.Throw<ArgumentOutOfRangeException>(() => profile.WeightAt(-1));
        Should.Throw<ArgumentOutOfRangeException>(() => profile.WeightAt(86_400));
    }
}
