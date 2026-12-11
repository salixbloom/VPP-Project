using Shouldly;
using Sim.Core.Random;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// The validation and boundary paths of <see cref="SimRandom"/>.
/// <para>
/// Written because branch coverage fell when 1.5 landed, which is the same signal 1.3 and 1.4 both
/// gave: new rejection paths that nothing exercises. The argument is the one
/// <c>RegionPartition.Validate</c> established in 1.2 - a guard whose rejections are untested is not
/// known to reject anything - and here the guards protect the coordinate packing, where a silent
/// overflow would alias two different purposes onto the same values.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class SimRandomEdgeCaseTests
{
    private const ulong Seed = 0x0123_4567_89AB_CDEFUL;

    [Fact]
    public void A_purpose_or_draw_index_outside_its_field_is_rejected()
    {
        // The purpose and the draw index share one 32-bit counter word, 16 bits each. Letting
        // either overflow would shift bits into the other and silently alias two coordinates - the
        // reason these are checked rather than masked.
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.Bits(
            Seed, 1, (DrawPurpose)(SimRandom.MaxPurpose + 1), 0, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.Bits(
            Seed, 1, (DrawPurpose)(-1), 0, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.Bits(
            Seed, 1, DrawPurpose.BaseLoadNoise, 0, SimRandom.MaxDrawIndex + 1));
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.Bits(
            Seed, 1, DrawPurpose.BaseLoadNoise, 0, -1));

        // The boundaries themselves are legal.
        _ = SimRandom.Bits(Seed, 1, (DrawPurpose)SimRandom.MaxPurpose, 0, 0);
        _ = SimRandom.Bits(Seed, 1, DrawPurpose.BaseLoadNoise, 0, SimRandom.MaxDrawIndex);
    }

    [Fact]
    public void The_purpose_and_draw_index_do_not_alias_each_other()
    {
        // The specific failure the packing must avoid: purpose 1 draw 0 must not equal purpose 0
        // draw 65536 (which is rejected) nor purpose 0 draw 1 shifted. Checked by sampling the
        // corners of both fields.
        HashSet<(uint, uint, uint, uint)> seen = [];

        foreach (int purpose in new[] { 0, 1, 2, 255, 256, SimRandom.MaxPurpose })
        {
            foreach (int draw in new[] { 0, 1, 255, 256, SimRandom.MaxDrawIndex })
            {
                var bits = SimRandom.Bits(Seed, 7, (DrawPurpose)purpose, 1_000, draw);
                seen.Add(bits).ShouldBeTrue(
                    $"purpose {purpose} draw {draw} collided with another coordinate");
            }
        }

        seen.Count.ShouldBe(30);
    }

    [Fact]
    public void Negative_and_large_sim_times_are_handled_rather_than_rejected()
    {
        // Sim time is a signed long and a scenario may place its epoch anywhere, including before
        // it. The cast to unsigned must not throw, and distinct instants must stay distinct.
        HashSet<(uint, uint, uint, uint)> seen = [];

        foreach (long time in new[] { long.MinValue, -86_400L, -1L, 0L, 1L, 1L << 32, long.MaxValue })
        {
            seen.Add(SimRandom.Bits(Seed, 3, DrawPurpose.OccupantEvent, time, 0))
                .ShouldBeTrue($"sim time {time} collided with another instant");
        }

        seen.Count.ShouldBe(7);
    }

    [Fact]
    public void Uniform_range_rejects_an_empty_or_inverted_range_and_respects_its_bounds()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.UniformRange(
            Seed, 1, DrawPurpose.DeviceQuirk, 0, 0, min: 5.0, max: 5.0));
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.UniformRange(
            Seed, 1, DrawPurpose.DeviceQuirk, 0, 0, min: 5.0, max: 1.0));

        for (uint home = 0; home < 500; home++)
        {
            double value = SimRandom.UniformRange(
                Seed, home, DrawPurpose.DeviceQuirk, 0, 0, min: -3.0, max: 7.0);

            value.ShouldBeGreaterThanOrEqualTo(-3.0);
            value.ShouldBeLessThan(7.0);
        }
    }

    [Fact]
    public void Unit_noise_stays_in_its_declared_range()
    {
        // BaseLoad's non-negativity property depends on this range, so it is asserted here rather
        // than assumed from the uniform it is derived from.
        for (uint home = 0; home < 2_000; home++)
        {
            float noise = SimRandom.UnitNoise(
                Seed, home, DrawPurpose.BaseLoadNoise, 1_234, 0);

            noise.ShouldBeGreaterThanOrEqualTo(-1.0f);
            noise.ShouldBeLessThan(1.0f);
        }
    }

    [Fact]
    public void Normal_rejects_a_negative_standard_deviation_and_accepts_zero()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.Normal(
            Seed, 1, DrawPurpose.ThermalVariation, 0, 0, mean: 0.0, standardDeviation: -1.0));

        // Zero is legal and must give exactly the mean - a degenerate distribution is a reasonable
        // way to switch variation off per archetype without a separate flag.
        SimRandom.Normal(Seed, 1, DrawPurpose.ThermalVariation, 0, 0, 4.5, 0.0)
            .ShouldBe(4.5);
    }

    [Fact]
    public void Exponential_rejects_a_non_positive_rate()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.Exponential(
            Seed, 1, DrawPurpose.CommsFault, 0, 0, rate: 0.0));
        Should.Throw<ArgumentOutOfRangeException>(() => SimRandom.Exponential(
            Seed, 1, DrawPurpose.CommsFault, 0, 0, rate: -1.0));

        // And never returns infinity, which -log(u) would for u exactly zero. The implementation
        // uses -log(1 - u) precisely to avoid it; this is the assertion that pins that choice.
        for (uint home = 0; home < 2_000; home++)
        {
            double value = SimRandom.Exponential(
                Seed, home, DrawPurpose.CommsFault, 0, 0, rate: 1.0);

            double.IsFinite(value).ShouldBeTrue();
            value.ShouldBeGreaterThanOrEqualTo(0.0);
        }
    }

    [Fact]
    public void Categorical_rejects_weight_sets_it_cannot_sample()
    {
        Should.Throw<ArgumentException>(() => SimRandom.Categorical(
            Seed, 1, DrawPurpose.VehicleSession, 0, 0, ReadOnlySpan<double>.Empty));

        Should.Throw<ArgumentException>(() => SimRandom.Categorical(
            Seed, 1, DrawPurpose.VehicleSession, 0, 0, new double[] { 0.0, 0.0 }));

        Should.Throw<ArgumentException>(() => SimRandom.Categorical(
            Seed, 1, DrawPurpose.VehicleSession, 0, 0, new double[] { 1.0, -1.0 }));

        // A single bucket is always chosen, and trailing zero-weight buckets never are - the case
        // the fallback loop in the implementation exists for.
        SimRandom.Categorical(Seed, 1, DrawPurpose.VehicleSession, 0, 0, new double[] { 1.0 })
            .ShouldBe(0);

        for (uint home = 0; home < 2_000; home++)
        {
            SimRandom.Categorical(
                Seed, home, DrawPurpose.VehicleSession, 0, 0, new double[] { 1.0, 0.0, 0.0 })
                .ShouldBe(0, "only the non-zero bucket may ever be chosen");
        }
    }

    [Fact]
    public void The_unspecified_purpose_is_usable_but_distinct()
    {
        // Unspecified exists so a defaulted field is visibly wrong, not so it throws: a draw on it
        // must still work, and must not share values with a real purpose.
        double unspecified = SimRandom.Uniform(Seed, 1, DrawPurpose.Unspecified, 0, 0);
        double baseLoad = SimRandom.Uniform(Seed, 1, DrawPurpose.BaseLoadNoise, 0, 0);

        unspecified.ShouldNotBe(baseLoad);
        unspecified.ShouldBeInRange(0.0, 1.0);
    }

    [Fact]
    public void The_round_count_is_the_standard_ten()
    {
        // Pinned, because the known-answer vectors are specific to ten rounds. A future
        // "optimisation" that reduced it would fail the vectors, but this says why in one line.
        Philox4x32.Rounds.ShouldBe(10);
    }
}
