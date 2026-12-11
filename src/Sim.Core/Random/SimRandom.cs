namespace Sim.Core.Random;

/// <summary>
/// The engine-facing randomness API: every value a pure function of
/// <c>(global seed, home ID, purpose, sim time, draw index)</c>, exactly as decision 0008 specifies.
/// <para>
/// <b>No mutable state, anywhere.</b> There is no object to construct, no sequence to advance and
/// nothing to snapshot. That is what makes results independent of thread count, of the order the
/// engine visits homes, and of which engine is running - which is the property 1.14's equivalence
/// tests between the reference and event-driven engines will depend on entirely.
/// </para>
/// <para>
/// <b>Draw index is a required argument on every call.</b> Decision 0008 names the hazard: a call
/// site that forgets to vary the draw index silently gets the same value twice, and the helpers
/// should "make it awkward to hit". No default is provided, so the coordinate has to be stated.
/// It cannot be made impossible - passing a constant still compiles - but it cannot be forgotten
/// by omission.
/// </para>
/// <para>
/// <b>How the coordinates map onto Philox</b> (128-bit counter, 64-bit key):
/// </para>
/// <code>
/// key[0] = seed low 32           counter[0] = home id
/// key[1] = seed high 32          counter[1] = sim time, low 32 bits
///                                counter[2] = (purpose &lt;&lt; 16) | draw index
///                                counter[3] = sim time, high 32 bits
/// </code>
/// <para>
/// Sim time's low 32 bits cover 136 years of seconds, so <c>counter[3]</c> is zero for any
/// plausible run and is carried anyway rather than discarded - truncating it would make two instants
/// 136 years apart collide, which is the kind of thing that works until a scenario sets an epoch
/// far from the present.
/// </para>
/// </summary>
public static class SimRandom
{
    /// <summary>Maximum purpose number, since it shares a counter word with the draw index.</summary>
    public const int MaxPurpose = 0xFFFF;

    /// <summary>Maximum draw index for a single (home, purpose, instant).</summary>
    public const int MaxDrawIndex = 0xFFFF;

    /// <summary>2^53, the scale for forming a double from 53 random bits.</summary>
    private const double TwoPow53 = 9007199254740992.0;

    /// <summary>2^26, used to combine two words into a 53-bit mantissa.</summary>
    private const double TwoPow26 = 67108864.0;

    /// <summary>
    /// The four raw output words for a coordinate tuple. Everything else is derived from this.
    /// </summary>
    /// <param name="seed">Global scenario seed.</param>
    /// <param name="homeId">The home this draw belongs to. Decision 0005 makes ids <c>uint</c>.</param>
    /// <param name="purpose">What the draw is for.</param>
    /// <param name="simTimeSeconds">Sim time (decision 0003).</param>
    /// <param name="drawIndex">
    /// Which draw this is within the same home, purpose and instant. Must be varied for independent
    /// values.
    /// </param>
    /// <returns>Four 32-bit words.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The purpose or draw index is outside <c>[0, 65535]</c>.
    /// </exception>
    public static (uint W0, uint W1, uint W2, uint W3) Bits(
        ulong seed, uint homeId, DrawPurpose purpose, long simTimeSeconds, int drawIndex)
    {
        int purposeNumber = (int)purpose;

        ArgumentOutOfRangeException.ThrowIfNegative(purposeNumber);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(purposeNumber, MaxPurpose);
        ArgumentOutOfRangeException.ThrowIfNegative(drawIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(drawIndex, MaxDrawIndex);

        ulong time = (ulong)simTimeSeconds;

        return Philox4x32.Bijection(
            counter0: homeId,
            counter1: (uint)time,
            counter2: ((uint)purposeNumber << 16) | (uint)drawIndex,
            counter3: (uint)(time >> 32),
            key0: (uint)seed,
            key1: (uint)(seed >> 32));
    }

    /// <summary>
    /// A uniform double in <c>[0, 1)</c>, with a full 53-bit mantissa.
    /// </summary>
    /// <param name="seed">Global scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="purpose">What the draw is for.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="drawIndex">Draw index within this home, purpose and instant.</param>
    /// <returns>A value in <c>[0, 1)</c>.</returns>
    public static double Uniform(
        ulong seed, uint homeId, DrawPurpose purpose, long simTimeSeconds, int drawIndex)
    {
        (uint w0, uint w1, _, _) = Bits(seed, homeId, purpose, simTimeSeconds, drawIndex);
        return ToUnit(w0, w1);
    }

    /// <summary>
    /// A uniform double in <c>[min, max)</c>.
    /// </summary>
    /// <param name="seed">Global scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="purpose">What the draw is for.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="drawIndex">Draw index.</param>
    /// <param name="min">Inclusive lower bound.</param>
    /// <param name="max">Exclusive upper bound.</param>
    /// <returns>A value in <c>[min, max)</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="max"/> is not above <paramref name="min"/>.</exception>
    public static double UniformRange(
        ulong seed,
        uint homeId,
        DrawPurpose purpose,
        long simTimeSeconds,
        int drawIndex,
        double min,
        double max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(max, min);

        return min + (Uniform(seed, homeId, purpose, simTimeSeconds, drawIndex) * (max - min));
    }

    /// <summary>
    /// Zero-mean noise in <c>[-1, 1)</c> - the shape <see cref="Devices.BaseLoad"/> takes.
    /// </summary>
    /// <param name="seed">Global scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="purpose">What the draw is for.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="drawIndex">Draw index.</param>
    /// <returns>A value in <c>[-1, 1)</c>.</returns>
    public static float UnitNoise(
        ulong seed, uint homeId, DrawPurpose purpose, long simTimeSeconds, int drawIndex) =>
        (float)((Uniform(seed, homeId, purpose, simTimeSeconds, drawIndex) * 2.0) - 1.0);

    /// <summary>
    /// A standard normal pair by the Box-Muller transform.
    /// <para>
    /// Returned as a pair because Box-Muller produces two independent values from two uniforms and
    /// discarding one would waste half the entropy of a call. A caller needing only one should take
    /// <c>A</c> and leave <c>B</c>; a caller needing two gets them for the price of one Philox
    /// evaluation, which is the expensive part.
    /// </para>
    /// <para>
    /// Box-Muller rather than a ziggurat: the ziggurat is faster but <b>rejection-based</b>, so the
    /// number of uniforms consumed varies with the values drawn. With a counter-based generator that
    /// is a real problem - "draw index" would stop being a fixed coordinate and start depending on
    /// the data, which breaks the pure-function property decision 0008 is built on. Box-Muller
    /// consumes exactly two uniforms every time.
    /// </para>
    /// </summary>
    /// <param name="seed">Global scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="purpose">What the draw is for.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="drawIndex">Draw index.</param>
    /// <returns>Two independent standard normal values.</returns>
    public static (double A, double B) NormalPair(
        ulong seed, uint homeId, DrawPurpose purpose, long simTimeSeconds, int drawIndex)
    {
        (uint w0, uint w1, uint w2, uint w3) =
            Bits(seed, homeId, purpose, simTimeSeconds, drawIndex);

        double u1 = ToUnit(w0, w1);
        double u2 = ToUnit(w2, w3);

        // Box-Muller needs log(u1) with u1 > 0. A zero is astronomically unlikely but not
        // impossible, and log(0) is -infinity, so it is nudged to the smallest representable
        // positive unit rather than left to produce NaN in a million-home run.
        if (u1 <= 0.0)
        {
            u1 = 1.0 / TwoPow53;
        }

        double radius = Math.Sqrt(-2.0 * Math.Log(u1));
        double angle = 2.0 * Math.PI * u2;

        return (radius * Math.Cos(angle), radius * Math.Sin(angle));
    }

    /// <summary>
    /// A normal draw with the given mean and standard deviation.
    /// </summary>
    /// <param name="seed">Global scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="purpose">What the draw is for.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="drawIndex">Draw index.</param>
    /// <param name="mean">Mean.</param>
    /// <param name="standardDeviation">Standard deviation. Must not be negative.</param>
    /// <returns>A normal value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="standardDeviation"/> is negative.</exception>
    public static double Normal(
        ulong seed,
        uint homeId,
        DrawPurpose purpose,
        long simTimeSeconds,
        int drawIndex,
        double mean = 0.0,
        double standardDeviation = 1.0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(standardDeviation);

        (double a, _) = NormalPair(seed, homeId, purpose, simTimeSeconds, drawIndex);
        return mean + (a * standardDeviation);
    }

    /// <summary>
    /// An exponential draw by inverse transform - the waiting-time distribution occupant and comms
    /// events need.
    /// </summary>
    /// <param name="seed">Global scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="purpose">What the draw is for.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="drawIndex">Draw index.</param>
    /// <param name="rate">Rate parameter, events per unit time. Must be positive.</param>
    /// <returns>A non-negative waiting time with mean <c>1 / rate</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rate"/> is not positive.</exception>
    public static double Exponential(
        ulong seed,
        uint homeId,
        DrawPurpose purpose,
        long simTimeSeconds,
        int drawIndex,
        double rate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate);

        double u = Uniform(seed, homeId, purpose, simTimeSeconds, drawIndex);

        // -log(1 - u) rather than -log(u): u is in [0, 1), so 1 - u is in (0, 1] and the log is
        // always finite. Using -log(u) would hit log(0) when u is exactly zero, which a [0, 1)
        // uniform can produce.
        return -Math.Log(1.0 - u) / rate;
    }

    /// <summary>
    /// A categorical draw: the index of a bucket chosen in proportion to its weight.
    /// </summary>
    /// <param name="seed">Global scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="purpose">What the draw is for.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="drawIndex">Draw index.</param>
    /// <param name="weights">
    /// Non-negative weights, not required to sum to 1. A zero-weight bucket is never chosen.
    /// </param>
    /// <returns>An index into <paramref name="weights"/>.</returns>
    /// <exception cref="ArgumentException">
    /// The weights are empty, contain a negative value, or sum to zero.
    /// </exception>
    public static int Categorical(
        ulong seed,
        uint homeId,
        DrawPurpose purpose,
        long simTimeSeconds,
        int drawIndex,
        ReadOnlySpan<double> weights)
    {
        if (weights.Length == 0)
        {
            throw new ArgumentException("A categorical draw needs at least one bucket.", nameof(weights));
        }

        double total = 0.0;
        for (int i = 0; i < weights.Length; i++)
        {
            if (weights[i] < 0.0)
            {
                throw new ArgumentException(
                    $"Weight {i} is negative ({weights[i]}).", nameof(weights));
            }

            total += weights[i];
        }

        if (total <= 0.0)
        {
            throw new ArgumentException(
                "Categorical weights sum to zero, so no bucket can be chosen.", nameof(weights));
        }

        double target = Uniform(seed, homeId, purpose, simTimeSeconds, drawIndex) * total;

        double cumulative = 0.0;
        for (int i = 0; i < weights.Length; i++)
        {
            cumulative += weights[i];
            if (target < cumulative)
            {
                return i;
            }
        }

        // Only reachable through float rounding when target lands within an ulp of the total.
        // Returning the last non-zero bucket keeps the zero-weight guarantee, which a bare
        // "return last" would break for a weight set ending in zeros.
        for (int i = weights.Length - 1; i >= 0; i--)
        {
            if (weights[i] > 0.0)
            {
                return i;
            }
        }

        throw new InvalidOperationException(
            "No positive weight found despite a positive total, which should be impossible.");
    }

    /// <summary>
    /// Combines two 32-bit words into a double in <c>[0, 1)</c> with 53 significant bits.
    /// </summary>
    /// <param name="high">Word supplying the top 27 bits.</param>
    /// <param name="low">Word supplying the bottom 26 bits.</param>
    /// <returns>A value in <c>[0, 1)</c>.</returns>
    private static double ToUnit(uint high, uint low)
    {
        // 27 bits + 26 bits = 53, which is exactly a double's mantissa. Taking the TOP bits of
        // each word rather than the bottom matters for generators whose low bits are weaker;
        // Philox's are not, but the construction costs nothing and removes the question.
        double upper = high >> 5;
        double lower = low >> 6;
        return ((upper * TwoPow26) + lower) / TwoPow53;
    }
}
