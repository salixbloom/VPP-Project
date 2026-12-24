namespace Sim.CityBuilder;

/// <summary>
/// SplitMix64, used as a <i>keyed hash</i> for offline city generation (<c>PLAN.md</c> 1.1).
/// <para>
/// <b>Why not <see cref="Random"/>.</b> <c>PLAN.md</c> 1.1 requires that the same parameters and
/// seed produce a <b>byte-identical</b> city file, and 1.12 builds golden files on top of that.
/// <see cref="Random"/> cannot underwrite either: the framework does not guarantee its sequence
/// across .NET versions, and it changed in practice at .NET 6. A city file regenerated after an SDK
/// upgrade would then differ for no reason in this repository, and every golden file would appear
/// to regress. Pinning the algorithm here makes the guarantee <i>ours</i> rather than the
/// framework's - the only way a determinism claim of this kind can be honest.
/// </para>
/// <para>
/// <b>Why not the counter-based RNG from decision 0008.</b> That record mandates a Philox-style
/// generator for the <i>engine</i>, where draws must be reproducible at any thread count and in any
/// visitation order - and it deliberately leaves the algorithm unpinned, because
/// <c>PLAN.md</c> 1.5 chooses it and validates it against published reference vectors. Picking one
/// here would pre-empt that decision for the wrong reasons. City generation is offline,
/// single-threaded and fixed-order, so it does not need what 0008 is for.
/// </para>
/// <para>
/// <b>What it is used for anyway.</b> Despite being sequential-capable, this is applied in a
/// counter-based <i>style</i>: every draw is a pure function of a coordinate tuple
/// (<see cref="Mix(ulong, ulong, ulong)"/>), keyed on home index. That buys a property worth having
/// at this stage - changing the home count does not reshuffle the devices of homes that already
/// existed - which a sequential stream would destroy.
/// </para>
/// <para>
/// SplitMix64 is from Steele, Lea and Flood (2014), as used by Java's <c>SplittableRandom</c>. It is
/// a 64-bit mixing function over a counter: fast, well-distributed, and simple enough that the
/// implementation below is obviously the published algorithm rather than an approximation of it.
/// It is <b>not</b> cryptographic and is not used as though it were.
/// </para>
/// </summary>
internal static class SplitMix64
{
    /// <summary>The golden-ratio increment from the published algorithm.</summary>
    private const ulong Gamma = 0x9E3779B97F4A7C15UL;

    /// <summary>
    /// The SplitMix64 finalizer: mixes one 64-bit value into a well-distributed 64-bit result.
    /// <para>
    /// Constants are from the published algorithm and must not be "tidied". They are chosen for
    /// avalanche behaviour, and changing a digit silently degrades distribution in a way no test
    /// here would notice quickly.
    /// </para>
    /// </summary>
    internal static ulong Finalize(ulong z)
    {
        z += Gamma;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>
    /// Hashes a coordinate tuple into a 64-bit value. Pure: the same tuple always gives the same
    /// result, on any machine and in any order.
    /// </summary>
    /// <param name="seed">The city seed.</param>
    /// <param name="stream">
    /// Which decision is being made - see <see cref="CityStream"/>. Separating streams is what stops
    /// the choice of battery adoption from shifting the choice of EV adoption for the same home.
    /// </param>
    /// <param name="index">The home index, or another coordinate within the stream.</param>
    internal static ulong Mix(ulong seed, ulong stream, ulong index)
    {
        // Each coordinate is finalized before being combined, so that small, correlated inputs -
        // home indices 0, 1, 2 ... - do not produce correlated outputs. Combining first and mixing
        // once is the obvious shortcut and it leaks structure into the low bits.
        ulong h = Finalize(seed);
        h = Finalize(h ^ Finalize(stream));
        h = Finalize(h ^ Finalize(index));
        return h;
    }

    /// <summary>
    /// A uniform double in [0, 1) from a coordinate tuple.
    /// <para>
    /// Uses the top 53 bits, which is the number a double can represent exactly. Taking the low bits
    /// or using a modulo would bias the result; this construction is the standard one and is exact.
    /// </para>
    /// </summary>
    internal static double NextDouble(ulong seed, ulong stream, ulong index) =>
        (Mix(seed, stream, index) >> 11) * (1.0 / 9007199254740992.0);

    /// <summary>
    /// A uniform integer in [0, <paramref name="exclusiveUpperBound"/>) from a coordinate tuple,
    /// without modulo bias.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The bound is not positive.</exception>
    internal static int NextInt(
        ulong seed, ulong stream, ulong index, int exclusiveUpperBound)
    {
        if (exclusiveUpperBound <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(exclusiveUpperBound), exclusiveUpperBound, "The bound must be positive.");
        }

        // Lemire's multiply-shift reduction: unbiased for a bound that divides 2^64, and biased by
        // at most one part in 2^64/bound otherwise - immeasurably small for the bounds used here,
        // and without the rejection loop that would make draw counts input-dependent. A plain
        // `% bound` would favour low values whenever the bound is not a power of two.
        ulong value = Mix(seed, stream, index);
        return (int)(((UInt128)value * (ulong)exclusiveUpperBound) >> 64);
    }
}

/// <summary>
/// Stream identifiers for city generation. Every random decision names one, so that adding a new
/// decision cannot perturb the values drawn for existing ones.
/// <para>
/// Values are explicit and <b>must never be reordered or reused</b>: they are part of what makes a
/// seed reproduce a city, so renumbering them silently invalidates every stored city file and golden
/// file. Add new streams at the end.
/// </para>
/// </summary>
internal enum CityStream : ulong
{
    /// <summary>Whether a home has a battery.</summary>
    BatteryAdoption = 1,

    /// <summary>Whether a home has an EV charger.</summary>
    EvChargerAdoption = 2,

    /// <summary>Whether a home has solar PV.</summary>
    SolarPvAdoption = 3,

    /// <summary>Whether a home has a heat pump.</summary>
    HeatPumpAdoption = 4,

    /// <summary>Whether a home has a controllable water heater.</summary>
    WaterHeaterAdoption = 5,

    /// <summary>Whether a device is enrolled for VPP dispatch, given that it exists.</summary>
    Enrollment = 6,

    /// <summary>
    /// Which housing archetype a home is, deciding its envelope, HVAC equipment and schedule.
    /// A stream of its own so the housing mix cannot correlate with device adoption.
    /// </summary>
    Archetype = 7,

    /// <summary>
    /// Which household schedule a home has. Separate from <see cref="Archetype"/> because the two
    /// are independent in reality - a retired household can live in any kind of house - and
    /// sharing a stream would correlate them.
    /// </summary>
    HouseholdSchedule = 8,

    /// <summary>The settings in each generated thermostat profile (decision 0080).</summary>
    ThermostatSettings = 9,

    /// <summary>Which generated thermostat profile a home has.</summary>
    ThermostatChoice = 10,

    /// <summary>Which residential parcel a home is placed on (decision 0086).</summary>
    Parcel = 11,
}
