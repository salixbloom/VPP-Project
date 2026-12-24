namespace Sim.CityBuilder;

/// <summary>
/// Inputs to city generation (<c>PLAN.md</c> 1.1: "home count, circuits, transformers per circuit,
/// homes per transformer, device adoption rates, seed").
/// <para>
/// <b>These four size parameters over-determine the city.</b> A city with 100,000 homes, 50
/// circuits, 20 transformers per circuit and 100 homes per transformer has capacity for 100,000
/// homes exactly - but nothing forces the numbers to agree, and three different readings are
/// possible when they do not: derive the home count, derive the transformer count, or reject the
/// input. Silently preferring one would make a typo produce a plausible-looking city of the wrong
/// size.
/// </para>
/// <para>
/// The rule here: <b>home count is authoritative; the other three define capacity, which must be
/// sufficient; and <see cref="Validate"/> rejects anything else.</b> Homes are then distributed as
/// evenly as possible, so a city may have transformers that are not full - which is realistic - but
/// never a home with nowhere to live.
/// </para>
/// </summary>
/// <param name="HomeCount">Total homes. Authoritative.</param>
/// <param name="SubstationCount">
/// Substations. Decision 0006 requires the level even though <c>PLAN.md</c> 1.1 does not list it as
/// a parameter: "every circuit to one substation" is one of 1.1's own property tests, which cannot
/// be written without it.
/// </param>
/// <param name="CircuitCount">
/// Circuits. Decision 0006 makes the circuit the unit of parallelism, so this is also the region
/// count that <c>PLAN.md</c> 1.2 parallelises over.
/// </param>
/// <param name="TransformersPerCircuit">Transformers in each circuit.</param>
/// <param name="HomesPerTransformer">Maximum homes on one transformer.</param>
/// <param name="Adoption">Device adoption rates.</param>
/// <param name="ScheduleMix">
/// Relative weights over <c>OccupancyProfile.All</c>, deciding the household mix. Null means an
/// even split. Independent of <paramref name="ArchetypeMix"/>: the housing stock and who lives in
/// it are separate questions, and a VPP's evening flexibility depends far more on the second.
/// </param>
/// <param name="ArchetypeMix">
/// Relative weights over <c>HomeArchetype.All</c>, deciding the housing mix. Null means an even
/// split. The weights are relative, not percentages, so they need not sum to anything.
/// <para>
/// This is what connects a generated city to 1.3's thermal model: without it every home would share
/// one envelope and one kind of HVAC, and the single most important driver of the winter peak - the
/// share of homes on resistance heat versus heat pumps versus gas - would not be a parameter at all.
/// </para>
/// </param>
/// <param name="CircuitHomes">
/// Homes on each circuit when placement decided them (decision 0086), or null to share homes evenly.
/// Each circuit then gets as many transformers as it needs and TransformersPerCircuit is unused.
/// </param>
/// <param name="Seed">
/// The city seed. The same parameters and seed must produce a byte-identical file; see
/// <see cref="SplitMix64"/> for why that guarantee is not delegated to <see cref="Random"/>.
/// </param>
internal sealed record CityParameters(
    int HomeCount,
    int SubstationCount,
    int CircuitCount,
    int TransformersPerCircuit,
    int HomesPerTransformer,
    AdoptionRates Adoption,
    ulong Seed,
    double[]? ArchetypeMix = null,
    double[]? ScheduleMix = null,
    int[]? CircuitHomes = null)
{
    /// <summary>
    /// A small city for tests and examples. Not a claim about Spokane - <c>PLAN.md</c> 1.7 owns
    /// realistic topology sizing, and 1.13 owns validation against real data.
    /// </summary>
    internal static CityParameters Small { get; } = new(
        HomeCount: 1_000,
        SubstationCount: 1,
        CircuitCount: 4,
        TransformersPerCircuit: 10,
        HomesPerTransformer: 30,
        Adoption: AdoptionRates.Default,
        Seed: 1);

    /// <summary>Total homes the topology can hold.</summary>
    internal long Capacity =>
        (long)CircuitCount * TransformersPerCircuit * HomesPerTransformer;

    /// <summary>
    /// Throws if the parameters cannot describe a city.
    /// <para>
    /// Every check here is a mistake that would otherwise produce a city that looks fine and is
    /// wrong, which is worse than a crash: a zero-circuit city silently has no regions to
    /// parallelise, and an under-capacity one silently drops homes.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A count is not positive.</exception>
    /// <exception cref="ArgumentException">
    /// The topology cannot hold <see cref="HomeCount"/> homes, or there are fewer circuits than
    /// substations.
    /// </exception>
    internal void Validate()
    {
        ThrowIfNotPositive(HomeCount, nameof(HomeCount));
        ThrowIfNotPositive(SubstationCount, nameof(SubstationCount));
        ThrowIfNotPositive(CircuitCount, nameof(CircuitCount));
        ThrowIfNotPositive(TransformersPerCircuit, nameof(TransformersPerCircuit));
        ThrowIfNotPositive(HomesPerTransformer, nameof(HomesPerTransformer));

        ArgumentNullException.ThrowIfNull(Adoption);
        Adoption.Validate();

        if (CircuitCount < SubstationCount)
        {
            // Decision 0006: every circuit belongs to exactly one substation. Fewer circuits than
            // substations would leave a substation with no circuits, which is representable but
            // meaningless, and it would break the "every circuit to one substation" property test
            // in a confusing way rather than here.
            throw new ArgumentException(
                $"{nameof(CircuitCount)} ({CircuitCount}) must be at least " +
                $"{nameof(SubstationCount)} ({SubstationCount}), so every substation has a circuit.",
                nameof(CircuitCount));
        }

        if (CircuitHomes is not null)
        {
            if (CircuitHomes.Length != CircuitCount || CircuitHomes.Any(homes => homes <= 0)
                || CircuitHomes.Sum(homes => (long)homes) != HomeCount)
            {
                throw new ArgumentException(
                    $"{nameof(CircuitHomes)} must give every circuit at least one home and add up to {nameof(HomeCount)}.",
                    nameof(CircuitHomes));
            }
        }
        else if (Capacity < HomeCount)
        {
            throw new ArgumentException(
                $"The topology holds {Capacity} homes " +
                $"({CircuitCount} circuits x {TransformersPerCircuit} transformers x " +
                $"{HomesPerTransformer} homes) but {nameof(HomeCount)} is {HomeCount}. " +
                "Home count is authoritative, so raise the topology or lower the home count.",
                nameof(HomeCount));
        }
    }

    private static void ThrowIfNotPositive(int value, string name)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be positive.");
        }
    }
}

/// <summary>
/// Per-device adoption rates, each a fraction of homes in [0, 1].
/// <para>
/// Independent per device: a home may have both a battery and solar, which is the common real
/// pairing. Correlating them - solar owners being likelier to own a battery - is deliberately not
/// modelled here, because the correlation is an empirical claim and <c>PLAN.md</c> 1.13 is where
/// claims about reality get checked against data. An invented correlation would be indistinguishable
/// from a measured one once it is in the code.
/// </para>
/// </summary>
/// <param name="Battery">Fraction of homes with a battery.</param>
/// <param name="EvCharger">Fraction with an EV charger.</param>
/// <param name="SolarPv">Fraction with solar PV.</param>
/// <param name="HeatPump">Fraction with a heat pump.</param>
/// <param name="WaterHeater">Fraction with a controllable water heater.</param>
/// <param name="Enrollment">
/// Fraction of eligible devices enrolled for VPP dispatch. Applied per device, not per home:
/// <c>DeviceInfo.enrolled</c> is per device, and an owner can enrol a battery while refusing to let
/// the utility touch the water heater.
/// </param>
internal sealed record AdoptionRates(
    double Battery,
    double EvCharger,
    double SolarPv,
    double HeatPump,
    double WaterHeater,
    double Enrollment)
{
    /// <summary>
    /// Placeholder rates, <b>not</b> measured from Spokane. Deliberately round numbers so nobody
    /// mistakes them for data: <c>PLAN.md</c> 1.7 and 1.13 own realistic rates and their sources.
    /// </summary>
    internal static AdoptionRates Default { get; } = new(
        Battery: 0.05,
        EvCharger: 0.10,
        SolarPv: 0.15,
        HeatPump: 0.30,
        WaterHeater: 0.40,
        Enrollment: 0.50);

    /// <summary>Every device type has no adoption - a city of plain homes. Useful in tests.</summary>
    internal static AdoptionRates None { get; } = new(0, 0, 0, 0, 0, 0);

    /// <summary>Throws if any rate is outside [0, 1] or not a number.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A rate is invalid.</exception>
    internal void Validate()
    {
        ThrowIfNotFraction(Battery, nameof(Battery));
        ThrowIfNotFraction(EvCharger, nameof(EvCharger));
        ThrowIfNotFraction(SolarPv, nameof(SolarPv));
        ThrowIfNotFraction(HeatPump, nameof(HeatPump));
        ThrowIfNotFraction(WaterHeater, nameof(WaterHeater));
        ThrowIfNotFraction(Enrollment, nameof(Enrollment));
    }

    private static void ThrowIfNotFraction(double value, string name)
    {
        // NaN fails every comparison, so it needs naming explicitly: `!(v >= 0 && v <= 1)` would
        // catch it, but `v < 0 || v > 1` would not, and that is the easy mistake here.
        if (double.IsNaN(value) || value < 0.0 || value > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                name, value, $"{name} must be a fraction in [0, 1].");
        }
    }
}
