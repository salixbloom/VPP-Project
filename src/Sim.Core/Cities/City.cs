using Sim.Core.Thermal;

namespace Sim.Core.Cities;

/// <summary>
/// A generated city in struct-of-arrays form (<c>PLAN.md</c> 1.1, 1.2).
/// <para>
/// Arrays rather than objects because <c>PLAN.md</c> 1.2 steps every home every second at up to
/// 1,000,000 homes: an object per home would scatter the working set across the heap and make the
/// step loop memory-bound on pointer chasing. One array per field keeps each sweep sequential.
/// </para>
/// <para>
/// <b>Homes are sorted by circuit, then transformer</b> (decision 0006), which is what makes every
/// region a contiguous range in every array. That is the property the whole parallel decomposition
/// rests on: a worker owns <c>[start, start+count)</c> and writes nothing outside it, so there are
/// no locks and no false sharing. <see cref="CircuitRanges"/> and <see cref="TransformerRanges"/>
/// are those ranges, and 1.1's property tests assert they are contiguous, non-overlapping and
/// cover every home.
/// </para>
/// <para>
/// This type is a loaded city, not a mutable builder. Generation lives in <c>Sim.CityBuilder</c>
/// and the binary format in <see cref="CityFile"/>.
/// </para>
/// </summary>
public sealed class City
{
    /// <summary>Creates a city from already-sorted arrays. Prefer <see cref="CityFile"/> or the builder.</summary>
    /// <param name="homeIds">Per-home external id, indexed by home index.</param>
    /// <param name="homeTransformerIndex">Per-home transformer index.</param>
    /// <param name="homeCircuitIndex">Per-home circuit index.</param>
    /// <param name="transformerCircuitIndex">Per-transformer circuit index.</param>
    /// <param name="circuitSubstationIndex">Per-circuit substation index.</param>
    /// <param name="circuitRanges">Home range per circuit.</param>
    /// <param name="transformerRanges">Home range per transformer.</param>
    /// <param name="devices">Device tables, one per kind present.</param>
    /// <param name="substationCount">Number of substations.</param>
    /// <param name="homeScheduleIndex">
    /// Per-home index into <c>OccupancyProfile.All</c>, giving each home its household schedule.
    /// Optional: <c>null</c> gives every home schedule 0. Independent of the archetype on purpose -
    /// a retired household can live in any kind of house, and tying the two would make the housing
    /// mix and the behavioural mix the same parameter.
    /// </param>
    /// <param name="homeArchetypeIndex">
    /// Per-home index into <c>HomeArchetype.All</c>, giving each home its envelope, HVAC equipment
    /// and thermostat schedule. Optional: pass <c>null</c> and every home gets archetype 0, which
    /// keeps the constructor usable from benchmarks and from tests that care only about topology.
    /// </param>
    /// <param name="thermostats">Optional hourly thermostat profiles shared by households.</param>
    /// <param name="homeThermostatIndex">One profile index per home when profiles are provided.</param>
    public City(
        uint[] homeIds,
        int[] homeTransformerIndex,
        int[] homeCircuitIndex,
        int[] transformerCircuitIndex,
        int[] circuitSubstationIndex,
        RegionRange[] circuitRanges,
        RegionRange[] transformerRanges,
        IReadOnlyList<DeviceTable> devices,
        int substationCount,
        int[]? homeArchetypeIndex = null,
        int[]? homeScheduleIndex = null,
        HourlyThermostat[]? thermostats = null,
        int[]? homeThermostatIndex = null)
    {
        ArgumentNullException.ThrowIfNull(homeIds);
        ArgumentNullException.ThrowIfNull(homeTransformerIndex);
        ArgumentNullException.ThrowIfNull(homeCircuitIndex);
        ArgumentNullException.ThrowIfNull(transformerCircuitIndex);
        ArgumentNullException.ThrowIfNull(circuitSubstationIndex);
        ArgumentNullException.ThrowIfNull(circuitRanges);
        ArgumentNullException.ThrowIfNull(transformerRanges);
        ArgumentNullException.ThrowIfNull(devices);

        _homeIds = homeIds;
        _homeTransformerIndex = homeTransformerIndex;
        _homeCircuitIndex = homeCircuitIndex;
        _transformerCircuitIndex = transformerCircuitIndex;
        _circuitSubstationIndex = circuitSubstationIndex;
        _circuitRanges = circuitRanges;
        _transformerRanges = transformerRanges;
        Devices = devices;
        SubstationCount = substationCount;

        // Defaulting to archetype 0 rather than requiring the array keeps every existing caller
        // working and makes the common test case - "I only care about topology" - free. A home
        // always HAS an archetype; the question is only whether the caller chose it.
        _homeArchetypeIndex = homeArchetypeIndex ?? new int[homeIds.Length];

        if (_homeArchetypeIndex.Length != homeIds.Length)
        {
            throw new ArgumentException(
                $"There are {homeIds.Length} homes but {_homeArchetypeIndex.Length} archetype " +
                "indices.", nameof(homeArchetypeIndex));
        }

        _thermostats = thermostats is null ? [] : [.. thermostats];
        _homeThermostatIndex = homeThermostatIndex is null ? [] : [.. homeThermostatIndex];
        if ((_thermostats.Length == 0 && _homeThermostatIndex.Length != 0)
            || (_thermostats.Length != 0 && _homeThermostatIndex.Length != homeIds.Length)
            || _thermostats.Length > homeIds.Length
            || _thermostats.Any(profile => profile is null)
            || _homeThermostatIndex.Any(index => (uint)index >= (uint)_thermostats.Length))
        {
            throw new ArgumentException("Thermostat profiles and home indices must agree with the city.", nameof(homeThermostatIndex));
        }

        _homeScheduleIndex = homeScheduleIndex ?? new int[homeIds.Length];

        if (_homeScheduleIndex.Length != homeIds.Length)
        {
            throw new ArgumentException(
                $"There are {homeIds.Length} homes but {_homeScheduleIndex.Length} schedule " +
                "indices.", nameof(homeScheduleIndex));
        }
    }

    // Private arrays exposed as ReadOnlySpan below. A loaded city is INPUT: the engine's mutable
    // per-tick state is separate (PLAN.md 1.2), so handing out writable arrays would let any caller
    // corrupt the topology every later invariant depends on. Spans also keep access zero-copy,
    // which returning defensive copies - what CA1819 would otherwise push towards - would destroy
    // at 1,000,000 homes.
    private readonly uint[] _homeIds;
    private readonly int[] _homeTransformerIndex;
    private readonly int[] _homeCircuitIndex;
    private readonly int[] _transformerCircuitIndex;
    private readonly int[] _circuitSubstationIndex;
    private readonly RegionRange[] _circuitRanges;
    private readonly RegionRange[] _transformerRanges;
    private readonly int[] _homeArchetypeIndex;
    private readonly int[] _homeScheduleIndex;
    private readonly HourlyThermostat[] _thermostats;
    private readonly int[] _homeThermostatIndex;

    /// <summary>Per-home external id. Decision 0005: ids on the wire are <c>uint32</c>.</summary>
    public ReadOnlySpan<uint> HomeIds => _homeIds;

    /// <summary>Per-home transformer index, into <see cref="TransformerCircuitIndex"/>.</summary>
    public ReadOnlySpan<int> HomeTransformerIndex => _homeTransformerIndex;

    /// <summary>
    /// Per-home circuit index. Derivable from the transformer, but stored because the step loop
    /// needs it per home every tick and an indirection through the transformer array would be an
    /// extra random read per home.
    /// </summary>
    public ReadOnlySpan<int> HomeCircuitIndex => _homeCircuitIndex;

    /// <summary>Per-transformer circuit index.</summary>
    public ReadOnlySpan<int> TransformerCircuitIndex => _transformerCircuitIndex;

    /// <summary>Per-circuit substation index.</summary>
    public ReadOnlySpan<int> CircuitSubstationIndex => _circuitSubstationIndex;

    /// <summary>
    /// Home range per circuit. Decision 0006 makes the circuit the unit of parallelism, so these
    /// are the ranges <c>PLAN.md</c> 1.2 hands to workers.
    /// </summary>
    public ReadOnlySpan<RegionRange> CircuitRanges => _circuitRanges;

    /// <summary>Home range per transformer, for aggregation.</summary>
    public ReadOnlySpan<RegionRange> TransformerRanges => _transformerRanges;

    /// <summary>
    /// Per-home index into <c>HomeArchetype.All</c>. The archetype carries the home's envelope,
    /// HVAC equipment and thermostat schedule, so this is what connects a generated city to 1.3's
    /// thermal model.
    /// <para>
    /// An index rather than the parameters themselves: a handful of archetypes are shared across a
    /// million homes, so per-home storage is 4 bytes instead of a record's worth, and a
    /// recalibration in 1.13 edits one table rather than every city file.
    /// </para>
    /// </summary>
    public ReadOnlySpan<int> HomeArchetypeIndex => _homeArchetypeIndex;

    /// <summary>
    /// Per-home index into <c>OccupancyProfile.All</c> - the household's schedule, which decides
    /// when it is home and therefore when it is flexible.
    /// </summary>
    public ReadOnlySpan<int> HomeScheduleIndex => _homeScheduleIndex;

    /// <summary>Shared hourly thermostat profiles. An empty table uses the archetype schedules.</summary>
    public ReadOnlySpan<HourlyThermostat> Thermostats => _thermostats;

    /// <summary>Per-home index into <see cref="Thermostats"/>, or empty when profiles are absent.</summary>
    public ReadOnlySpan<int> HomeThermostatIndex => _homeThermostatIndex;

    /// <summary>Device tables, one per kind that has at least one device.</summary>
    public IReadOnlyList<DeviceTable> Devices { get; }

    /// <summary>Number of substations.</summary>
    public int SubstationCount { get; }

    /// <summary>Total homes.</summary>
    public int HomeCount => _homeIds.Length;

    /// <summary>Total transformers.</summary>
    public int TransformerCount => _transformerRanges.Length;

    /// <summary>Total circuits, which is also the region count.</summary>
    public int CircuitCount => _circuitRanges.Length;

    /// <summary>Total devices across every table.</summary>
    public int DeviceCount
    {
        get
        {
            int total = 0;
            for (int i = 0; i < Devices.Count; i++)
            {
                total += Devices[i].Count;
            }

            return total;
        }
    }
}

/// <summary>
/// A contiguous half-open range of home indices, <c>[Start, Start + Count)</c>.
/// <para>
/// Half-open because it composes: the end of one range is the start of the next, so a set of ranges
/// tiles the home array with no off-by-one at the joins. Inclusive ends are where that goes wrong.
/// </para>
/// </summary>
/// <param name="Start">First home index.</param>
/// <param name="Count">
/// Number of homes. May be zero - a transformer with no homes is representable, because homes are
/// distributed evenly and the last transformer of a circuit can come up empty.
/// </param>
public readonly record struct RegionRange(int Start, int Count)
{
    /// <summary>One past the last home index.</summary>
    public int End => Start + Count;
}

/// <summary>
/// All devices of one kind, in struct-of-arrays form (<c>PLAN.md</c> 1.2: "one table per device
/// type, each with <c>homeIdx[]</c>").
/// <para>
/// One table per kind rather than one table with a kind column, because the step loop runs a
/// different kernel per kind: a batched sweep over batteries has no branch on device type, which is
/// the point of the layout.
/// </para>
/// <para>
/// <see cref="HomeIndices"/> is ascending, so a sweep over a device table touches the home arrays in
/// increasing order and stays within a circuit's range while that circuit's devices are processed.
/// </para>
/// </summary>
public sealed class DeviceTable
{
    /// <summary>Creates a device table.</summary>
    /// <param name="kind">The device kind.</param>
    /// <param name="deviceIds">External device ids.</param>
    /// <param name="homeIndices">Home index per device, ascending.</param>
    /// <param name="maxChargeKw">Nameplate draw limit, positive per decision 0001.</param>
    /// <param name="maxDischargeKw">Nameplate export limit as a positive magnitude.</param>
    /// <param name="capacityKwh">Storage capacity, zero for devices that store nothing.</param>
    /// <param name="enrolled">Whether each device is enrolled for VPP dispatch.</param>
    /// <exception cref="ArgumentException">The arrays have different lengths.</exception>
    public DeviceTable(
        DeviceKind kind,
        uint[] deviceIds,
        int[] homeIndices,
        float[] maxChargeKw,
        float[] maxDischargeKw,
        double[] capacityKwh,
        bool[] enrolled)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);
        ArgumentNullException.ThrowIfNull(homeIndices);
        ArgumentNullException.ThrowIfNull(maxChargeKw);
        ArgumentNullException.ThrowIfNull(maxDischargeKw);
        ArgumentNullException.ThrowIfNull(capacityKwh);
        ArgumentNullException.ThrowIfNull(enrolled);

        int count = deviceIds.Length;
        if (homeIndices.Length != count
            || maxChargeKw.Length != count
            || maxDischargeKw.Length != count
            || capacityKwh.Length != count
            || enrolled.Length != count)
        {
            // Checked rather than trusted: a struct-of-arrays layout has no compiler-enforced tie
            // between the columns, so a short array is a silent out-of-range or, worse, a silent
            // misalignment that reads another device's value.
            throw new ArgumentException(
                $"Device table for {kind} has mismatched column lengths: " +
                $"ids {deviceIds.Length}, homes {homeIndices.Length}, " +
                $"maxCharge {maxChargeKw.Length}, maxDischarge {maxDischargeKw.Length}, " +
                $"capacity {capacityKwh.Length}, enrolled {enrolled.Length}.",
                nameof(deviceIds));
        }

        Kind = kind;
        _deviceIds = deviceIds;
        _homeIndices = homeIndices;
        _maxChargeKw = maxChargeKw;
        _maxDischargeKw = maxDischargeKw;
        _capacityKwh = capacityKwh;
        _enrolled = enrolled;
    }

    private readonly uint[] _deviceIds;
    private readonly int[] _homeIndices;
    private readonly float[] _maxChargeKw;
    private readonly float[] _maxDischargeKw;
    private readonly double[] _capacityKwh;
    private readonly bool[] _enrolled;

    /// <summary>The device kind this table holds.</summary>
    public DeviceKind Kind { get; }

    /// <summary>External device ids.</summary>
    public ReadOnlySpan<uint> DeviceIds => _deviceIds;

    /// <summary>Home index per device, ascending.</summary>
    public ReadOnlySpan<int> HomeIndices => _homeIndices;

    /// <summary>Nameplate draw limit in kW, positive.</summary>
    public ReadOnlySpan<float> MaxChargeKw => _maxChargeKw;

    /// <summary>Nameplate export limit in kW as a positive magnitude.</summary>
    public ReadOnlySpan<float> MaxDischargeKw => _maxDischargeKw;

    /// <summary>Storage capacity in kWh. Decision 0007: energy is double.</summary>
    public ReadOnlySpan<double> CapacityKwh => _capacityKwh;

    /// <summary>Whether each device is enrolled for VPP dispatch.</summary>
    public ReadOnlySpan<bool> Enrolled => _enrolled;

    /// <summary>Number of devices in this table.</summary>
    public int Count => _deviceIds.Length;
}
