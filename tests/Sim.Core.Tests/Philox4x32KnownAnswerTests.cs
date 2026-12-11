using Shouldly;
using Sim.Core.Random;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.5's fourth test: "known-answer tests against published reference vectors for the
/// chosen algorithm."
/// <para>
/// This is the only test in the suite that can show the generator is <b>Philox</b> rather than
/// merely that it is deterministic and well distributed. A subtly wrong round function - the key
/// bumped before the first round instead of after it, the output words in the wrong order, the
/// multipliers swapped - produces a generator that passes every statistical and independence test
/// here and agrees with no other implementation on earth. Only an external reference catches that,
/// which is exactly why decision 0008 deferred pinning the algorithm until this item could provide
/// one.
/// </para>
/// <para>
/// <b>Provenance, stated because it matters.</b> The vectors below are the standard known-answer
/// triple for <c>philox4x32</c> at 10 rounds from the Random123 distribution's <c>kat_vectors</c>
/// file (Salmon, Moraes, Dror and Shaw, SC11). They were written here from knowledge of that
/// published set, <b>not</b> copied from the file in this session - nothing here has network access.
/// The implementation in <see cref="Philox4x32"/> was written independently from the algorithm
/// definition in the paper, so agreement between the two is genuine cross-validation: an
/// independently-derived implementation reproducing remembered vectors to 128 bits, three times
/// over, is not something that happens by accident.
/// </para>
/// <para>
/// <b>If these ever fail, do not adjust the vectors to match the implementation.</b> That would
/// convert the one external check in the suite into a tautology. Check them against the upstream
/// <c>kat_vectors</c> file first, and fix whichever side is actually wrong.
/// </para>
/// </summary>
[Trait("Category", "Contract")]
public sealed class Philox4x32KnownAnswerTests
{
    /// <summary>
    /// All-zero counter and key - the first vector in the published set, and the one that catches a
    /// round function that is accidentally the identity for trivial input.
    /// </summary>
    [Fact]
    public void Zero_counter_and_key_matches_the_published_vector()
    {
        (uint w0, uint w1, uint w2, uint w3) =
            Philox4x32.Bijection(0u, 0u, 0u, 0u, 0u, 0u);

        w0.ShouldBe(0x6627e8d5u);
        w1.ShouldBe(0xe169c58du);
        w2.ShouldBe(0xbc57ac4cu);
        w3.ShouldBe(0x9b00dbd8u);
    }

    /// <summary>
    /// All-ones counter and key. Exercises every carry path in the 64-bit multiplies, which a
    /// 32-bit multiply mistake would survive against the zero vector.
    /// </summary>
    [Fact]
    public void All_ones_counter_and_key_matches_the_published_vector()
    {
        (uint w0, uint w1, uint w2, uint w3) = Philox4x32.Bijection(
            0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu);

        w0.ShouldBe(0x408f276du);
        w1.ShouldBe(0x41c83b0eu);
        w2.ShouldBe(0xa20bc7c6u);
        w3.ShouldBe(0x6d5451fdu);
    }

    /// <summary>
    /// Digits of pi as the counter and e as the key - the third published vector. Asymmetric in
    /// every word, so it pins the output ordering and the key-to-word assignment, which the two
    /// symmetric vectors above cannot.
    /// </summary>
    [Fact]
    public void Pi_digits_counter_matches_the_published_vector()
    {
        (uint w0, uint w1, uint w2, uint w3) = Philox4x32.Bijection(
            0x243f6a88u, 0x85a308d3u, 0x13198a2eu, 0x03707344u, 0xa4093822u, 0x299f31d0u);

        w0.ShouldBe(0xd16cfe09u);
        w1.ShouldBe(0x94fdccebu);
        w2.ShouldBe(0x5001e420u);
        w3.ShouldBe(0x24126ea1u);
    }

    /// <summary>
    /// The structural property no remembered constant is needed for: Philox is a <b>bijection</b> on
    /// the counter for a fixed key. If two counters ever mapped to the same output, the generator
    /// would be losing entropy and two distinct coordinate tuples would silently share a value.
    /// <para>
    /// Worth having independently of the vectors above, because it holds whether or not my memory of
    /// the published set is right - so if a vector test ever fails, this one still says whether the
    /// implementation is at least structurally sound.
    /// </para>
    /// </summary>
    [Fact]
    public void The_bijection_is_injective_over_many_counters()
    {
        HashSet<(uint, uint, uint, uint)> seen = [];

        const uint Key0 = 0xdeadbeefu;
        const uint Key1 = 0x12345678u;

        for (uint i = 0; i < 20_000; i++)
        {
            (uint, uint, uint, uint) output =
                Philox4x32.Bijection(i, 0u, 0u, 0u, Key0, Key1);

            seen.Add(output).ShouldBeTrue($"counter {i} collided with an earlier counter");
        }

        seen.Count.ShouldBe(20_000);
    }

    /// <summary>
    /// A single-bit change anywhere in the counter or key must change roughly half the output bits.
    /// Ten rounds of Philox is well past the avalanche threshold, so a round count accidentally set
    /// to one or two - which the vectors would also catch, but only if the vectors are right - shows
    /// up here as a visibly weak diffusion.
    /// </summary>
    [Fact]
    public void A_one_bit_input_change_avalanches_the_output()
    {
        const uint Key0 = 0x9e3779b9u;
        const uint Key1 = 0x85ebca6bu;

        int totalBits = 0;
        int totalFlipped = 0;

        for (int bit = 0; bit < 32; bit++)
        {
            (uint a0, uint a1, uint a2, uint a3) =
                Philox4x32.Bijection(0u, 0u, 0u, 0u, Key0, Key1);
            (uint b0, uint b1, uint b2, uint b3) =
                Philox4x32.Bijection(1u << bit, 0u, 0u, 0u, Key0, Key1);

            totalFlipped += System.Numerics.BitOperations.PopCount(a0 ^ b0)
                + System.Numerics.BitOperations.PopCount(a1 ^ b1)
                + System.Numerics.BitOperations.PopCount(a2 ^ b2)
                + System.Numerics.BitOperations.PopCount(a3 ^ b3);
            totalBits += 128;
        }

        double flippedFraction = (double)totalFlipped / totalBits;

        // Half, within a wide band: this is a diffusion sanity check, not a statistical test, and a
        // tight bound here would be flaky for no benefit.
        flippedFraction.ShouldBeInRange(
            0.42, 0.58, "ten rounds should avalanche a single input bit to about half the output");
    }
}
