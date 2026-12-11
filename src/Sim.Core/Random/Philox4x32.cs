namespace Sim.Core.Random;

/// <summary>
/// Philox-4×32-10, the counter-based generator decision 0008 specifies and <c>PLAN.md</c> 1.5 pins.
/// <para>
/// A counter-based generator is a <b>keyed bijection</b>, not a stream: it maps a 128-bit counter
/// and a 64-bit key to 128 bits of output with no mutable state anywhere. That is the whole reason
/// decision 0008 chose this shape - a value can be computed on any thread, at any time, in any
/// order, and is always the same. Decision 0008's thread-count independence, which the reference
/// engine's determinism tests rest on, is a direct consequence rather than something to be
/// defended separately.
/// </para>
/// <para>
/// <b>The algorithm, written out so a reviewer can check it against the paper</b> (Salmon, Moraes,
/// Dror, Shaw, "Parallel Random Numbers: As Easy as 1, 2, 3", SC11) rather than having to trust
/// this implementation:
/// </para>
/// <code>
/// multipliers:  M0 = 0xD2511F53   M1 = 0xCD9E8D57
/// Weyl:         W0 = 0x9E3779B9   W1 = 0xBB67AE85
///
/// one round, given counter c[0..3] and key k[0..1]:
///     (hi0, lo0) = 64-bit product M0 * c[0], split high/low
///     (hi1, lo1) = 64-bit product M1 * c[2], split high/low
///     c' = [ hi1 ^ c[1] ^ k[0],  lo1,  hi0 ^ c[3] ^ k[1],  lo0 ]
///
/// ten rounds: apply the round once with the original key, then before each of the
///             remaining nine rounds bump the key by (W0, W1). Nine bumps, ten rounds.
/// </code>
/// <para>
/// <b>Why Philox rather than a hash.</b> A plain hash of the coordinate tuple would also be
/// stateless and order-independent, and 1.1's <c>SplitMix64</c> already does that for city
/// generation. The difference is that Philox is a bijection with published statistical credentials
/// and published known-answer vectors, so it can be shown correct against an external reference
/// rather than merely shown self-consistent - which is exactly what <c>PLAN.md</c> 1.5's fourth
/// test demands and what decision 0008 deferred to this item.
/// </para>
/// </summary>
public static class Philox4x32
{
    /// <summary>First multiplier from the paper.</summary>
    private const uint M0 = 0xD2511F53u;

    /// <summary>Second multiplier from the paper.</summary>
    private const uint M1 = 0xCD9E8D57u;

    /// <summary>Weyl increment for key word 0 - the golden-ratio constant.</summary>
    private const uint W0 = 0x9E3779B9u;

    /// <summary>Weyl increment for key word 1 - the square-root-of-3 constant.</summary>
    private const uint W1 = 0xBB67AE85u;

    /// <summary>Rounds. Ten is the standard, fully-tested variant.</summary>
    public const int Rounds = 10;

    /// <summary>
    /// The raw bijection: 128 bits of counter plus 64 bits of key to 128 bits of output.
    /// <para>
    /// Exposed because <c>PLAN.md</c> 1.5's known-answer tests are stated in exactly these terms -
    /// a counter, a key and four expected words - and routing them through the engine-facing
    /// coordinate API would test the coordinate packing at the same time, leaving a failure
    /// ambiguous between the two.
    /// </para>
    /// </summary>
    /// <param name="counter0">Counter word 0.</param>
    /// <param name="counter1">Counter word 1.</param>
    /// <param name="counter2">Counter word 2.</param>
    /// <param name="counter3">Counter word 3.</param>
    /// <param name="key0">Key word 0.</param>
    /// <param name="key1">Key word 1.</param>
    /// <returns>Four 32-bit output words.</returns>
    public static (uint W0, uint W1, uint W2, uint W3) Bijection(
        uint counter0,
        uint counter1,
        uint counter2,
        uint counter3,
        uint key0,
        uint key1)
    {
        uint c0 = counter0;
        uint c1 = counter1;
        uint c2 = counter2;
        uint c3 = counter3;
        uint k0 = key0;
        uint k1 = key1;

        for (int round = 0; round < Rounds; round++)
        {
            if (round > 0)
            {
                // The key is bumped BEFORE every round after the first, giving nine bumps across
                // ten rounds. Bumping before the first as well is the easiest way to get a
                // generator that looks plausible, passes every statistical test, and disagrees
                // with every published vector - which is precisely what the known-answer tests
                // are for.
                k0 += W0;
                k1 += W1;
            }

            ulong product0 = (ulong)M0 * c0;
            ulong product1 = (ulong)M1 * c2;

            uint hi0 = (uint)(product0 >> 32);
            uint lo0 = (uint)product0;
            uint hi1 = (uint)(product1 >> 32);
            uint lo1 = (uint)product1;

            uint next0 = hi1 ^ c1 ^ k0;
            uint next1 = lo1;
            uint next2 = hi0 ^ c3 ^ k1;
            uint next3 = lo0;

            c0 = next0;
            c1 = next1;
            c2 = next2;
            c3 = next3;
        }

        return (c0, c1, c2, c3);
    }
}
