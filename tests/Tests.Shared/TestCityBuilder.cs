using Sim.Core.Cities;

namespace Tests.Shared;

/// <summary>
/// A fluent builder for tiny hand-specified cities
/// (<c>PLAN.md</c> "Shared test infrastructure": "e.g. 3 homes on 1 transformer; home 2 has a
/// 10 kWh battery"). Deferred from 0.7 by decision 0036 because it needs the city model that 1.1
/// defines; this is that deferral discharged.
/// <para>
/// Distinct from <c>CityGenerator</c> on purpose. The generator makes a <i>random</i> city from
/// rates and a seed, which is the wrong tool for a test that needs to say "this home has a battery
/// and that one does not": you would be searching a generated city for a home that happens to match,
/// and the test would then depend on the seed. Here the topology is stated outright.
/// </para>
/// <para>
/// It produces the same <see cref="City"/> type the engine loads, and maintains the same invariants
/// - homes sorted by circuit then transformer, contiguous ranges - so a test city is not a special
/// case the engine has to tolerate.
/// </para>
/// </summary>
public sealed class TestCityBuilder
{
    private readonly List<TransformerSpec> _transformers = [];
    private int _substationCount = 1;

    /// <summary>
    /// Adds a transformer on the given circuit, holding <paramref name="homeCount"/> homes.
    /// <para>
    /// Transformers must be added in circuit order, which the builder checks rather than sorting:
    /// re-sorting silently would renumber the home indices a test just wrote assertions about.
    /// </para>
    /// </summary>
    /// <param name="circuit">Circuit index. Must not be lower than the previous transformer's.</param>
    /// <param name="homeCount">Homes on this transformer. May be zero.</param>
    /// <exception cref="ArgumentOutOfRangeException">The circuit or home count is negative.</exception>
    /// <exception cref="InvalidOperationException">Circuits are out of order.</exception>
    public TestCityBuilder WithTransformer(int circuit, int homeCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(circuit);
        ArgumentOutOfRangeException.ThrowIfNegative(homeCount);

        if (_transformers.Count > 0 && circuit < _transformers[^1].Circuit)
        {
            throw new InvalidOperationException(
                $"Transformers must be added in circuit order: circuit {circuit} after " +
                $"circuit {_transformers[^1].Circuit}. Homes are sorted by circuit then " +
                "transformer (decision 0006), and reordering here would change home indices.");
        }

        _transformers.Add(new TransformerSpec(circuit, homeCount));
        return this;
    }

    /// <summary>Sets the substation count. Circuits are spread over them in contiguous blocks.</summary>
    /// <param name="count">Substations. Must be positive and at most the circuit count.</param>
    public TestCityBuilder WithSubstations(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        _substationCount = count;
        return this;
    }

    /// <summary>
    /// Gives a device to specific homes, by home index.
    /// <para>
    /// Home indices, not ids: a test that says "home 2 has a battery" means the third home in the
    /// array, and translating through 1-based ids at every call site invites off-by-one errors in
    /// the tests themselves.
    /// </para>
    /// </summary>
    /// <param name="kind">The device kind.</param>
    /// <param name="homeIndices">Which homes get one. Sorted and de-duplicated.</param>
    /// <param name="maxChargeKw">Draw limit, positive per decision 0001.</param>
    /// <param name="maxDischargeKw">Export limit as a positive magnitude.</param>
    /// <param name="capacityKwh">Storage capacity, zero for devices that store nothing.</param>
    /// <param name="enrolled">Whether the devices are enrolled for dispatch.</param>
    public TestCityBuilder WithDevice(
        DeviceKind kind,
        IEnumerable<int> homeIndices,
        float? maxChargeKw = null,
        float? maxDischargeKw = null,
        double? capacityKwh = null,
        bool enrolled = true)
    {
        ArgumentNullException.ThrowIfNull(homeIndices);

        (float charge, float discharge, double kwh) = DefaultNameplate(kind);

        _devices.Add(new DeviceSpec(
            kind,
            [.. homeIndices.Distinct().Order()],
            maxChargeKw ?? charge,
            maxDischargeKw ?? discharge,
            capacityKwh ?? kwh,
            enrolled));

        return this;
    }

    /// <summary>
    /// Nameplate limits a device gets when the caller does not say.
    /// <para>
    /// <b>These used to default to zero, and that became a real hazard the moment the engine was
    /// wired up.</b> While steps 3 and 5 were stubs, a test injected device power directly and the
    /// nameplates were never read, so zero was harmless. Now local control derives power FROM the
    /// nameplates - so a zero-rated PV array exports nothing, a zero-capacity battery stores
    /// nothing, and any test using the defaults would quietly be driving dead devices while still
    /// passing. That is the same vacuity that has bitten this project repeatedly, arriving by a new
    /// route.
    /// </para>
    /// <para>
    /// The figures mirror <c>CityGenerator.Nameplate</c> deliberately: a city built for a test
    /// should behave like a generated one, and two tables of plausible numbers that drift apart
    /// would be worse than one.
    /// </para>
    /// <para>
    /// The shapes are those decision 0001 requires: PV only exports, chargers only draw, batteries
    /// do both.
    /// </para>
    /// </summary>
    /// <param name="kind">The device kind.</param>
    /// <returns>Charge limit, discharge limit and capacity.</returns>
    private static (float MaxChargeKw, float MaxDischargeKw, double CapacityKwh) DefaultNameplate(
        DeviceKind kind) => kind switch
        {
            DeviceKind.Battery => (5.0f, 5.0f, 13.5),
            DeviceKind.EvCharger => (7.2f, 0.0f, 0.0),
            DeviceKind.SolarPv => (0.0f, 6.0f, 0.0),
            DeviceKind.HeatPump => (4.0f, 0.0f, 0.0),
            DeviceKind.WaterHeater => (4.5f, 0.0f, 10.0),
            DeviceKind.BaseLoad => (0.0f, 0.0f, 0.0),
            _ => (0.0f, 0.0f, 0.0),
        };

    private readonly List<DeviceSpec> _devices = [];

    /// <summary>
    /// Builds the city.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// No transformers were added, or a device names a home that does not exist, or there are more
    /// substations than circuits.
    /// </exception>
    public City Build()
    {
        if (_transformers.Count == 0)
        {
            throw new InvalidOperationException(
                $"A city needs at least one transformer. Call {nameof(WithTransformer)} first.");
        }

        int homeCount = _transformers.Sum(t => t.HomeCount);
        if (homeCount == 0)
        {
            throw new InvalidOperationException("A city needs at least one home.");
        }

        // Circuit indices are whatever the caller used; map them to dense 0..n-1 so the arrays are
        // packed. A test saying "circuit 5" with no circuits 0-4 should get a one-circuit city, not
        // five empty ones.
        int[] circuits = [.. _transformers.Select(t => t.Circuit).Distinct().Order()];
        Dictionary<int, int> circuitIndex = new(circuits.Length);
        for (int i = 0; i < circuits.Length; i++)
        {
            circuitIndex[circuits[i]] = i;
        }

        int circuitCount = circuits.Length;

        if (_substationCount > circuitCount)
        {
            throw new InvalidOperationException(
                $"{_substationCount} substations but only {circuitCount} circuits; every " +
                "substation must have at least one circuit (decision 0006).");
        }

        uint[] homeIds = new uint[homeCount];
        int[] homeTransformerIndex = new int[homeCount];
        int[] homeCircuitIndex = new int[homeCount];
        int[] transformerCircuitIndex = new int[_transformers.Count];
        RegionRange[] transformerRanges = new RegionRange[_transformers.Count];

        int home = 0;
        for (int t = 0; t < _transformers.Count; t++)
        {
            TransformerSpec spec = _transformers[t];
            int circuit = circuitIndex[spec.Circuit];

            transformerCircuitIndex[t] = circuit;
            transformerRanges[t] = new RegionRange(home, spec.HomeCount);

            for (int i = 0; i < spec.HomeCount; i++)
            {
                homeIds[home] = (uint)(home + 1);
                homeTransformerIndex[home] = t;
                homeCircuitIndex[home] = circuit;
                home++;
            }
        }

        // Circuit ranges are derived from the home array rather than tracked separately, so they
        // cannot disagree with it.
        RegionRange[] circuitRanges = new RegionRange[circuitCount];
        for (int c = 0; c < circuitCount; c++)
        {
            int start = Array.IndexOf(homeCircuitIndex, c);
            int count = 0;
            for (int i = 0; i < homeCount; i++)
            {
                if (homeCircuitIndex[i] == c)
                {
                    count++;
                }
            }

            circuitRanges[c] = new RegionRange(start < 0 ? 0 : start, count);
        }

        int[] circuitSubstationIndex = new int[circuitCount];
        for (int c = 0; c < circuitCount; c++)
        {
            circuitSubstationIndex[c] = (int)((long)c * _substationCount / circuitCount);
        }

        List<DeviceTable> tables = new(_devices.Count);
        uint nextDeviceId = 1;

        foreach (DeviceSpec spec in _devices)
        {
            foreach (int index in spec.HomeIndices)
            {
                if (index < 0 || index >= homeCount)
                {
                    throw new InvalidOperationException(
                        $"Device {spec.Kind} names home index {index}, but the city has " +
                        $"{homeCount} homes (0..{homeCount - 1}).");
                }
            }

            int count = spec.HomeIndices.Length;
            uint[] ids = new uint[count];
            float[] charge = new float[count];
            float[] discharge = new float[count];
            double[] capacity = new double[count];
            bool[] enrolled = new bool[count];

            for (int i = 0; i < count; i++)
            {
                ids[i] = nextDeviceId++;
                charge[i] = spec.MaxChargeKw;
                discharge[i] = spec.MaxDischargeKw;
                capacity[i] = spec.CapacityKwh;
                enrolled[i] = spec.Enrolled;
            }

            tables.Add(new DeviceTable(
                spec.Kind, ids, spec.HomeIndices, charge, discharge, capacity, enrolled));
        }

        return new City(
            homeIds,
            homeTransformerIndex,
            homeCircuitIndex,
            transformerCircuitIndex,
            circuitSubstationIndex,
            circuitRanges,
            transformerRanges,
            tables,
            _substationCount);
    }

    /// <summary>
    /// The example from <c>PLAN.md</c>: three homes on one transformer, where home 2 has a 10 kWh
    /// battery. Kept as a named helper because it is the shape most unit tests want.
    /// </summary>
    public static City ThreeHomesOneBattery() =>
        new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 3)
            .WithDevice(
                DeviceKind.Battery,
                [2],
                maxChargeKw: 5.0f,
                maxDischargeKw: 5.0f,
                capacityKwh: 10.0)
            .Build();

    private readonly record struct TransformerSpec(int Circuit, int HomeCount);

    private sealed record DeviceSpec(
        DeviceKind Kind,
        int[] HomeIndices,
        float MaxChargeKw,
        float MaxDischargeKw,
        double CapacityKwh,
        bool Enrolled);
}
