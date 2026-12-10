using Sim.Core.Cities;

namespace Sim.Core.Engine;

/// <summary>
/// Mutable per-tick engine state in struct-of-arrays form (<c>PLAN.md</c> 1.2).
/// <para>
/// Separate from <see cref="City"/> on purpose: the city is immutable input - topology and nameplate
/// limits - while this is what changes every second. Keeping them apart is what lets the city be
/// handed out as <see cref="ReadOnlySpan{T}"/> and shared freely while the engine writes here.
/// </para>
/// <para>
/// Every array is allocated once, in the constructor, sized from the city. <c>PLAN.md</c> 1.2
/// requires zero allocations inside the step loop, so nothing here grows, and no method on this type
/// allocates.
/// </para>
/// <para>
/// <b>Aggregates are <see cref="double"/> while per-device state is <see cref="float"/></b>, per
/// decision 0007: instantaneous state is float, accumulators are double. Summing 1,000,000 float
/// home loads into a float would lose the small contributions entirely once the running total grew
/// large.
/// </para>
/// </summary>
public sealed class SimState
{
    private readonly float[] _homeNetKw;
    private readonly double[] _transformerNetKw;
    private readonly double[] _circuitNetKw;
    private readonly double[] _substationNetKw;
    private readonly DeviceState[] _devices;

    /// <summary>Allocates state for a city. The only allocation point.</summary>
    /// <param name="city">The city this state belongs to.</param>
    public SimState(City city)
    {
        ArgumentNullException.ThrowIfNull(city);

        City = city;

        _homeNetKw = new float[city.HomeCount];
        _transformerNetKw = new double[city.TransformerCount];
        _circuitNetKw = new double[city.CircuitCount];
        _substationNetKw = new double[city.SubstationCount];

        _devices = new DeviceState[city.Devices.Count];
        for (int i = 0; i < city.Devices.Count; i++)
        {
            _devices[i] = new DeviceState(city.Devices[i]);
        }

        SimTimeSeconds = 0;
    }

    /// <summary>The city this state belongs to.</summary>
    public City City { get; }

    /// <summary>
    /// Simulated seconds since the epoch (decision 0003). Advanced by the engine, never from the
    /// wall clock.
    /// </summary>
    public long SimTimeSeconds { get; internal set; }

    /// <summary>
    /// Per-home net load in kW. Decision 0001: positive draws from the grid, negative exports.
    /// </summary>
    public ReadOnlySpan<float> HomeNetKw => _homeNetKw;

    /// <summary>Per-transformer total in kW, the sum of its homes.</summary>
    public ReadOnlySpan<double> TransformerNetKw => _transformerNetKw;

    /// <summary>Per-circuit total in kW, the sum of its transformers.</summary>
    public ReadOnlySpan<double> CircuitNetKw => _circuitNetKw;

    /// <summary>Per-substation total in kW, the sum of its circuits.</summary>
    public ReadOnlySpan<double> SubstationNetKw => _substationNetKw;

    /// <summary>Per-device-table state, in the same order as <see cref="Cities.City.Devices"/>.</summary>
    public IReadOnlyList<DeviceState> Devices => _devices;

    /// <summary>
    /// Writable views, for the engine only. Public read access is spans; writes go through here so
    /// that a caller holding a <see cref="SimState"/> cannot corrupt it by accident.
    /// </summary>
    internal float[] HomeNetKwWritable => _homeNetKw;

    /// <inheritdoc cref="HomeNetKwWritable"/>
    internal double[] TransformerNetKwWritable => _transformerNetKw;

    /// <inheritdoc cref="HomeNetKwWritable"/>
    internal double[] CircuitNetKwWritable => _circuitNetKw;

    /// <inheritdoc cref="HomeNetKwWritable"/>
    internal double[] SubstationNetKwWritable => _substationNetKw;

    /// <inheritdoc cref="HomeNetKwWritable"/>
    internal DeviceState[] DevicesWritable => _devices;
}

/// <summary>
/// Mutable state for one device table (<c>PLAN.md</c> 1.2: "one table per device type, each with
/// <c>homeIdx[]</c>" - the <c>homeIdx</c> lives on the immutable <see cref="DeviceTable"/>; what
/// changes each tick lives here).
/// </summary>
public sealed class DeviceState
{
    private readonly float[] _powerKw;
    private readonly float[] _stateOfChargeFraction;
    private readonly float[] _temperatureC;

    /// <summary>Allocates state for one device table.</summary>
    /// <param name="table">The table this state shadows.</param>
    public DeviceState(DeviceTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        Kind = table.Kind;
        _powerKw = new float[table.Count];
        _stateOfChargeFraction = new float[table.Count];
        _temperatureC = new float[table.Count];
    }

    /// <summary>The device kind, matching the table.</summary>
    public DeviceKind Kind { get; }

    /// <summary>Per-device power in kW. Decision 0001: positive draws, negative exports.</summary>
    public ReadOnlySpan<float> PowerKw => _powerKw;

    /// <summary>Per-device stored fraction, 0 to 1. Zero for devices that store nothing.</summary>
    public ReadOnlySpan<float> StateOfChargeFraction => _stateOfChargeFraction;

    /// <summary>Per-device relevant temperature in degrees Celsius (decision 0002).</summary>
    public ReadOnlySpan<float> TemperatureC => _temperatureC;

    /// <summary>Number of devices.</summary>
    public int Count => _powerKw.Length;

    /// <inheritdoc cref="SimState.HomeNetKwWritable"/>
    internal float[] PowerKwWritable => _powerKw;

    /// <inheritdoc cref="SimState.HomeNetKwWritable"/>
    internal float[] StateOfChargeFractionWritable => _stateOfChargeFraction;

    /// <inheritdoc cref="SimState.HomeNetKwWritable"/>
    internal float[] TemperatureCWritable => _temperatureC;
}
