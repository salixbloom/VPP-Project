using Shouldly;
using Sim.Core.Random;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.5's statistical test: "uniform output passes chi-square and
/// Kolmogorov-Smirnov tests over large samples; derived distributions match their parameters."
/// <para>
/// <b>Sample sizes are the push-tier ones.</b> PLAN's category table runs <c>Statistical</c> with
/// "small samples" on every push and large ones nightly, so these use 100,000 draws - enough for
/// the critical values below to be meaningful and fast enough not to slow the push tier. A nightly
/// variant with larger samples belongs with whatever adds nightly-only statistical runs.
/// </para>
/// <para>
/// <b>Critical values are stated with their confidence level and derivation</b>, not chosen to make
/// the test pass. A statistical test with a tolerance tuned until green is worse than no test: it
/// looks like evidence and is not. These are standard two-sided bounds at roughly the 99.9% level,
/// so a correct generator fails about one run in a thousand - acceptable on a push tier, and the
/// reason the bounds are not tighter.
/// </para>
/// </summary>
[Trait("Category", "Statistical")]
public sealed class SimRandomStatisticalTests
{
    private const ulong Seed = 0x1357_9BDF_2468_ACE0UL;
    private const int SampleCount = 100_000;

    /// <summary>
    /// Draws a uniform sample by varying the home id, which is how the engine will actually use
    /// this - one draw per home per instant, rather than many draws at one home.
    /// </summary>
    private static double[] UniformSample(DrawPurpose purpose, long simTime, int drawIndex)
    {
        double[] values = new double[SampleCount];
        for (int i = 0; i < SampleCount; i++)
        {
            values[i] = SimRandom.Uniform(Seed, (uint)i, purpose, simTime, drawIndex);
        }

        return values;
    }

    /// <remarks>
    /// Several coordinate regions rather than one. Because the seed is fixed, these tests are
    /// <b>deterministic</b> - they cannot be flaky, which is a direct consequence of the generator
    /// being a pure function and is worth having. The cost is that one row samples only one path
    /// through the output space, so the rows sweep different purposes, instants and draw indices.
    /// </remarks>
    [Theory]
    [InlineData(DrawPurpose.BaseLoadNoise, 600, 0)]
    [InlineData(DrawPurpose.OccupantEvent, 86_400, 3)]
    [InlineData(DrawPurpose.CommsFault, 1_700_000_000, 7)]
    public void Uniform_output_passes_a_chi_square_test(
        DrawPurpose purpose, long simTime, int drawIndex)
    {
        const int Bins = 100;
        double[] sample = UniformSample(purpose, simTime, drawIndex);

        int[] counts = new int[Bins];
        foreach (double value in sample)
        {
            value.ShouldBeInRange(0.0, 1.0);
            int bin = Math.Min((int)(value * Bins), Bins - 1);
            counts[bin]++;
        }

        double expected = (double)SampleCount / Bins;
        double chiSquare = 0.0;
        foreach (int count in counts)
        {
            double difference = count - expected;
            chiSquare += difference * difference / expected;
        }

        // 99 degrees of freedom. The 99.9% critical value is about 148.2 and the 0.1% value about
        // 61.9; a correct generator lands near 99. Both tails are checked, because a chi-square
        // that is far too SMALL means the sample is suspiciously uniform - the signature of a
        // generator that stratifies rather than randomises.
        chiSquare.ShouldBeLessThan(148.2, $"chi-square {chiSquare:F1} over {Bins} bins is too high");
        chiSquare.ShouldBeGreaterThan(
            61.9, $"chi-square {chiSquare:F1} is implausibly low - too uniform to be random");
    }

    [Theory]
    [InlineData(DrawPurpose.OccupantEvent, 1_800, 1)]
    [InlineData(DrawPurpose.WaterDraw, 43_200, 0)]
    [InlineData(DrawPurpose.DeviceQuirk, 1_700_000_000, 9)]
    public void Uniform_output_passes_a_kolmogorov_smirnov_test(
        DrawPurpose purpose, long simTime, int drawIndex)
    {
        double[] sample = UniformSample(purpose, simTime, drawIndex);
        Array.Sort(sample);

        double maxDeviation = 0.0;
        for (int i = 0; i < sample.Length; i++)
        {
            // Both one-sided deviations of the empirical CDF from the identity.
            double below = sample[i] - ((double)i / sample.Length);
            double above = ((i + 1.0) / sample.Length) - sample[i];
            maxDeviation = Math.Max(maxDeviation, Math.Max(below, above));
        }

        // The asymptotic two-sided critical value is 1.949 / sqrt(n) at the 99.9% level, which is
        // about 0.00616 for 100,000 samples.
        double critical = 1.949 / Math.Sqrt(SampleCount);
        maxDeviation.ShouldBeLessThan(
            critical,
            $"KS statistic {maxDeviation:F6} exceeds the 99.9% critical value {critical:F6}");
    }

    [Fact]
    public void The_normal_helper_matches_its_parameters()
    {
        const double Mean = 3.5;
        const double Sd = 2.25;

        double sum = 0.0;
        double sumSquares = 0.0;
        int within1 = 0;
        int within2 = 0;
        int within3 = 0;

        for (int i = 0; i < SampleCount; i++)
        {
            double value = SimRandom.Normal(
                Seed, (uint)i, DrawPurpose.DeviceQuirk, 900, 0, Mean, Sd);

            sum += value;
            sumSquares += value * value;

            double z = Math.Abs(value - Mean) / Sd;
            if (z <= 1.0)
            {
                within1++;
            }

            if (z <= 2.0)
            {
                within2++;
            }

            if (z <= 3.0)
            {
                within3++;
            }
        }

        double mean = sum / SampleCount;
        double variance = (sumSquares / SampleCount) - (mean * mean);
        double sd = Math.Sqrt(variance);

        // Standard error of the mean is Sd/sqrt(n) ~ 0.0071, so 4 standard errors is ~0.029.
        Math.Abs(mean - Mean).ShouldBeLessThan(
            0.03, $"sample mean {mean:F4} should be near {Mean}");

        // Standard error of the sd is about Sd/sqrt(2n) ~ 0.005.
        Math.Abs(sd - Sd).ShouldBeLessThan(0.03, $"sample sd {sd:F4} should be near {Sd}");

        // The three-sigma rule, which catches a distribution with the right moments and the wrong
        // shape - a uniform scaled to the same mean and variance would fail all three of these
        // while passing both checks above.
        ((double)within1 / SampleCount).ShouldBeInRange(0.676, 0.690);
        ((double)within2 / SampleCount).ShouldBeInRange(0.951, 0.958);
        ((double)within3 / SampleCount).ShouldBeInRange(0.996, 0.999);
    }

    [Fact]
    public void The_normal_pair_returns_two_independent_values()
    {
        // Box-Muller's two outputs must be independent of each other, not merely both normal. A
        // sign error in the sine branch would produce a perfectly normal second value that was a
        // deterministic function of the first.
        double sumA = 0.0;
        double sumB = 0.0;
        double sumAb = 0.0;
        double sumAa = 0.0;
        double sumBb = 0.0;

        for (int i = 0; i < SampleCount; i++)
        {
            (double a, double b) = SimRandom.NormalPair(
                Seed, (uint)i, DrawPurpose.ThermalVariation, 1_200, 0);

            sumA += a;
            sumB += b;
            sumAb += a * b;
            sumAa += a * a;
            sumBb += b * b;
        }

        double meanA = sumA / SampleCount;
        double meanB = sumB / SampleCount;
        double correlation = ((sumAb / SampleCount) - (meanA * meanB))
            / (Math.Sqrt((sumAa / SampleCount) - (meanA * meanA))
                * Math.Sqrt((sumBb / SampleCount) - (meanB * meanB)));

        Math.Abs(correlation).ShouldBeLessThan(
            0.02, $"the two Box-Muller outputs correlate at {correlation:F4}");

        // Both must be standard normal, not just uncorrelated.
        Math.Abs(meanA).ShouldBeLessThan(0.02);
        Math.Abs(meanB).ShouldBeLessThan(0.02);
    }

    [Fact]
    public void The_exponential_helper_matches_its_rate()
    {
        const double Rate = 0.25;    // mean 4

        double sum = 0.0;
        int belowMedian = 0;
        double theoreticalMedian = Math.Log(2.0) / Rate;

        for (int i = 0; i < SampleCount; i++)
        {
            double value = SimRandom.Exponential(
                Seed, (uint)i, DrawPurpose.CommsFault, 300, 0, Rate);

            value.ShouldBeGreaterThanOrEqualTo(0.0);
            sum += value;

            if (value < theoreticalMedian)
            {
                belowMedian++;
            }
        }

        double mean = sum / SampleCount;

        // An exponential's sd equals its mean, so the standard error of the mean is 4/sqrt(n) ~
        // 0.0126; 4 standard errors is about 0.05.
        Math.Abs(mean - (1.0 / Rate)).ShouldBeLessThan(
            0.06, $"sample mean {mean:F4} should be near {1.0 / Rate}");

        // Half the mass below the median - a shape check the mean alone would not give.
        ((double)belowMedian / SampleCount).ShouldBeInRange(0.494, 0.506);
    }

    [Fact]
    public void The_categorical_helper_matches_its_weights()
    {
        double[] weights = [0.5, 0.25, 0.125, 0.125];
        int[] counts = new int[weights.Length];

        for (int i = 0; i < SampleCount; i++)
        {
            int bucket = SimRandom.Categorical(
                Seed, (uint)i, DrawPurpose.VehicleSession, 450, 0, weights);

            bucket.ShouldBeInRange(0, weights.Length - 1);
            counts[bucket]++;
        }

        double chiSquare = 0.0;
        for (int i = 0; i < weights.Length; i++)
        {
            double expected = weights[i] * SampleCount;
            double difference = counts[i] - expected;
            chiSquare += difference * difference / expected;
        }

        // 3 degrees of freedom; the 99.9% critical value is about 16.27.
        chiSquare.ShouldBeLessThan(
            16.27, $"categorical chi-square {chiSquare:F2} is too high for the given weights");

        // And a zero-weight bucket must never be chosen, which the chi-square would also catch but
        // only statistically - this is exact.
        double[] withZero = [1.0, 0.0, 1.0];
        for (int i = 0; i < 2_000; i++)
        {
            SimRandom.Categorical(Seed, (uint)i, DrawPurpose.VehicleSession, 450, 0, withZero)
                .ShouldNotBe(1, "a zero-weight bucket must never be chosen");
        }
    }

    /// <summary>
    /// The bits must be uniform per position, not merely the assembled doubles. A generator whose
    /// top bit was stuck would still produce a passable-looking uniform over [0, 0.5) and would
    /// fail here immediately.
    /// </summary>
    [Fact]
    public void Each_output_bit_is_balanced()
    {
        int[] oneCounts = new int[32];
        const int Draws = 20_000;

        for (int i = 0; i < Draws; i++)
        {
            (uint w0, _, _, _) = SimRandom.Bits(
                Seed, (uint)i, DrawPurpose.BaseLoadNoise, 60, 0);

            for (int bit = 0; bit < 32; bit++)
            {
                if ((w0 & (1u << bit)) != 0)
                {
                    oneCounts[bit]++;
                }
            }
        }

        // Standard error on a proportion of 0.5 over 20,000 draws is about 0.0035, so 4 standard
        // errors is roughly 0.014.
        for (int bit = 0; bit < 32; bit++)
        {
            double fraction = (double)oneCounts[bit] / Draws;
            fraction.ShouldBeInRange(
                0.480, 0.520, $"bit {bit} was set in {fraction:P2} of draws");
        }
    }
}
