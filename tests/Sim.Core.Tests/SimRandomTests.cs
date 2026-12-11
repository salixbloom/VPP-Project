using Shouldly;
using Sim.Core.Random;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.5's determinism test: "same inputs always give the same value, in any call
/// order."
/// <para>
/// This is the property the whole engine design rests on. Decision 0008 chose a counter-based
/// generator precisely so that thread count, home visitation order and engine choice cannot affect
/// results - and 1.2's determinism tests, 1.12's snapshots and 1.14's equivalence tests all inherit
/// from it. Unlike 1.2's thread-count test, which is a probabilistic backstop
/// ([0039](../../docs/decisions/0039-step-order-and-determinism.md)), this one is exact: a stateless
/// pure function either returns the same value or it does not.
/// </para>
/// </summary>
[Trait("Category", "Determinism")]
public sealed class SimRandomDeterminismTests
{
    private const ulong Seed = 0x5EED_1234_ABCD_0001UL;

    [Fact]
    public void The_same_coordinates_always_give_the_same_value()
    {
        for (uint home = 0; home < 50; home++)
        {
            double first = SimRandom.Uniform(Seed, home, DrawPurpose.BaseLoadNoise, 1_000, 0);

            // Re-asked immediately, and again after unrelated work. A cached or memoised
            // implementation would pass the first and a stateful one would fail the second.
            SimRandom.Uniform(Seed, home, DrawPurpose.BaseLoadNoise, 1_000, 0).ShouldBe(first);

            _ = SimRandom.Uniform(Seed, home + 7, DrawPurpose.OccupantEvent, 999, 3);
            _ = SimRandom.NormalPair(Seed, home, DrawPurpose.DeviceQuirk, 5, 1);

            SimRandom.Uniform(Seed, home, DrawPurpose.BaseLoadNoise, 1_000, 0).ShouldBe(first);
        }
    }

    /// <summary>
    /// "In any call order" taken literally: the same set of coordinates visited forwards, backwards
    /// and shuffled must produce identical values. This is what makes the reference engine and the
    /// event-driven engine comparable at all, since they visit homes in different orders by design.
    /// </summary>
    [Fact]
    public void Call_order_does_not_affect_any_value()
    {
        List<(uint Home, DrawPurpose Purpose, long Time, int Draw)> coordinates = [];

        for (uint home = 0; home < 40; home++)
        {
            coordinates.Add((home, DrawPurpose.BaseLoadNoise, 3_600 + home, 0));
            coordinates.Add((home, DrawPurpose.WaterDraw, 7_200, (int)(home % 5)));
        }

        Dictionary<(uint, DrawPurpose, long, int), double> forward = [];
        foreach ((uint home, DrawPurpose purpose, long time, int draw) in coordinates)
        {
            forward[(home, purpose, time, draw)] =
                SimRandom.Uniform(Seed, home, purpose, time, draw);
        }

        // Backwards.
        for (int i = coordinates.Count - 1; i >= 0; i--)
        {
            (uint home, DrawPurpose purpose, long time, int draw) = coordinates[i];
            SimRandom.Uniform(Seed, home, purpose, time, draw)
                .ShouldBe(forward[(home, purpose, time, draw)]);
        }

        // Shuffled by a fixed permutation - a stride that is coprime with the count, so it visits
        // every element exactly once without needing a random shuffle inside a determinism test.
        int stride = 17;
        for (int i = 0; i < coordinates.Count; i++)
        {
            (uint home, DrawPurpose purpose, long time, int draw) =
                coordinates[(i * stride) % coordinates.Count];

            SimRandom.Uniform(Seed, home, purpose, time, draw)
                .ShouldBe(forward[(home, purpose, time, draw)]);
        }
    }

    /// <summary>
    /// Values must also be identical when computed concurrently, since the engine draws inside
    /// <c>Parallel.For</c> over regions. A stateless function cannot fail this, which is the point -
    /// the test exists so that a future "optimisation" introducing shared state fails loudly here
    /// rather than as a rare determinism mismatch somewhere else.
    /// </summary>
    [Fact]
    public void Concurrent_draws_agree_with_serial_draws()
    {
        const int Count = 2_000;

        double[] serial = new double[Count];
        for (int i = 0; i < Count; i++)
        {
            serial[i] = SimRandom.Uniform(Seed, (uint)i, DrawPurpose.ThermalVariation, 42, 0);
        }

        double[] parallel = new double[Count];
        Parallel.For(0, Count, i =>
        {
            parallel[i] = SimRandom.Uniform(Seed, (uint)i, DrawPurpose.ThermalVariation, 42, 0);
        });

        parallel.ShouldBe(serial);
    }

    /// <summary>
    /// A different seed must change everything. Without this, a generator that ignored the seed
    /// would satisfy every other determinism assertion here perfectly.
    /// </summary>
    [Fact]
    public void A_different_seed_changes_the_values()
    {
        int differences = 0;

        for (uint home = 0; home < 200; home++)
        {
            double a = SimRandom.Uniform(Seed, home, DrawPurpose.BaseLoadNoise, 100, 0);
            double b = SimRandom.Uniform(Seed + 1, home, DrawPurpose.BaseLoadNoise, 100, 0);

            if (a != b)
            {
                differences++;
            }
        }

        differences.ShouldBe(200, "every home's value should change with the seed");
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.5's independence test: "changing one home's ID or one stream doesn't change any
/// other home's values."
/// </summary>
[Trait("Category", "Property")]
public sealed class SimRandomIndependenceTests
{
    private const ulong Seed = 0xA5A5_0F0F_1234_5678UL;

    /// <summary>
    /// The property decision 0008 singles out: adding a device type must not invalidate existing
    /// golden files. With a counter-based generator that is structural - home 5's values do not
    /// depend on whether home 6 drew anything - but it is asserted because the alternative design
    /// (per-home sequential streams) fails it silently and looks identical from the call site.
    /// </summary>
    [Fact]
    public void One_homes_draws_are_unaffected_by_every_other_coordinate()
    {
        const uint Subject = 12_345;
        double baseline = SimRandom.Uniform(Seed, Subject, DrawPurpose.OccupantEvent, 60, 2);

        // Draw for 500 other homes, every other purpose, many other times and draw indices.
        for (uint other = 0; other < 500; other++)
        {
            if (other == Subject)
            {
                continue;
            }

            foreach (DrawPurpose purpose in Enum.GetValues<DrawPurpose>())
            {
                _ = SimRandom.Uniform(Seed, other, purpose, 60, 2);
                _ = SimRandom.Uniform(Seed, other, purpose, 120, 7);
            }
        }

        SimRandom.Uniform(Seed, Subject, DrawPurpose.OccupantEvent, 60, 2).ShouldBe(baseline);
    }

    /// <summary>
    /// Each coordinate must actually be wired in. A generator that ignored, say, the draw index
    /// would pass every independence and determinism test above while silently returning the same
    /// value for every draw at an instant - which decision 0008 names as a real hazard.
    /// </summary>
    [Fact]
    public void Every_coordinate_changes_the_value()
    {
        double baseline = SimRandom.Uniform(Seed, 100, DrawPurpose.WaterDraw, 1_000, 3);

        SimRandom.Uniform(Seed, 101, DrawPurpose.WaterDraw, 1_000, 3)
            .ShouldNotBe(baseline, "home id must matter");
        SimRandom.Uniform(Seed, 100, DrawPurpose.CommsFault, 1_000, 3)
            .ShouldNotBe(baseline, "purpose must matter");
        SimRandom.Uniform(Seed, 100, DrawPurpose.WaterDraw, 1_001, 3)
            .ShouldNotBe(baseline, "sim time must matter");
        SimRandom.Uniform(Seed, 100, DrawPurpose.WaterDraw, 1_000, 4)
            .ShouldNotBe(baseline, "draw index must matter");
        SimRandom.Uniform(Seed + 1, 100, DrawPurpose.WaterDraw, 1_000, 3)
            .ShouldNotBe(baseline, "seed must matter");

        // And sim time beyond 2^32 seconds must not collide with the same instant modulo 2^32 -
        // the case counter[3] exists for.
        SimRandom.Uniform(Seed, 100, DrawPurpose.WaterDraw, 1_000L + (1L << 32), 3)
            .ShouldNotBe(baseline, "sim time above 2^32 must not alias");
    }

    /// <summary>
    /// Adjacent homes at the same instant must not be correlated. Sequential generators seeded by
    /// home id fail exactly this - adjacent seeds give adjacent streams - and it is the classic way
    /// a plausible-looking RNG scheme ruins a spatial simulation.
    /// </summary>
    [Fact]
    public void Adjacent_homes_at_the_same_instant_are_uncorrelated()
    {
        const int Count = 20_000;

        double sumA = 0.0;
        double sumB = 0.0;
        double sumAb = 0.0;
        double sumAa = 0.0;
        double sumBb = 0.0;

        for (uint home = 0; home < Count; home++)
        {
            double a = SimRandom.Uniform(Seed, home, DrawPurpose.BaseLoadNoise, 3_600, 0);
            double b = SimRandom.Uniform(Seed, home + 1, DrawPurpose.BaseLoadNoise, 3_600, 0);

            sumA += a;
            sumB += b;
            sumAb += a * b;
            sumAa += a * a;
            sumBb += b * b;
        }

        double meanA = sumA / Count;
        double meanB = sumB / Count;
        double covariance = (sumAb / Count) - (meanA * meanB);
        double sdA = Math.Sqrt((sumAa / Count) - (meanA * meanA));
        double sdB = Math.Sqrt((sumBb / Count) - (meanB * meanB));

        double correlation = covariance / (sdA * sdB);

        // The standard error of a correlation over 20,000 independent pairs is about 1/sqrt(n),
        // roughly 0.007, so 0.05 is a loose bound that still fails a structural correlation.
        Math.Abs(correlation).ShouldBeLessThan(
            0.05, $"adjacent homes correlated at {correlation:F4}");
    }
}
