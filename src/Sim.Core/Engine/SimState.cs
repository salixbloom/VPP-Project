using Sim.Core.Cities;
using Sim.Core.Thermal;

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
public sealed partial class SimState
{
    private readonly float[] _homeNetKw;
    private readonly double[] _transformerNetKw;
    private readonly double[] _circuitNetKw;
    private readonly double[] _substationNetKw;
    private readonly DeviceState[] _devices;
    private readonly float[] _homeIndoorC;
    private readonly HvacMode[] _homeHvacMode;

    /// <summary>Allocates state for a city. The only allocation point.</summary>
    /// <param name="city">The city this state belongs to.</param>
    /// <param name="initialBatterySocFraction">Initial battery energy fraction before the first step.</param>
    public SimState(City city, float initialBatterySocFraction = 0)
    {
        ArgumentNullException.ThrowIfNull(city);
        if (!float.IsFinite(initialBatterySocFraction) || initialBatterySocFraction is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(initialBatterySocFraction));
        }

        City = city;

        _homeNetKw = new float[city.HomeCount];
        _transformerNetKw = new double[city.TransformerCount];
        _circuitNetKw = new double[city.CircuitCount];
        _substationNetKw = new double[city.SubstationCount];

        _devices = new DeviceState[city.Devices.Count];
        for (int i = 0; i < city.Devices.Count; i++)
        {
            _devices[i] = new DeviceState(city.Devices[i]);
            if (_devices[i].Kind == DeviceKind.Battery)
            {
                Array.Fill(_devices[i].StateOfChargeFractionWritable, initialBatterySocFraction);
            }
        }

        // Per-home thermal state. Indoor temperature starts at each home's own comfort heating
        // setpoint rather than at a single global number, so a run does not open with every home
        // in a recovery transient that has nothing to do with the scenario.
        _homeIndoorC = new float[city.HomeCount];
        _homeHvacMode = new HvacMode[city.HomeCount];

        ReadOnlySpan<HomeArchetype> archetypes = HomeArchetype.All;
        ReadOnlySpan<int> archetypeIndex = city.HomeArchetypeIndex;

        for (int home = 0; home < city.HomeCount; home++)
        {
            HomeArchetype archetype = archetypes[archetypeIndex[home]];

            // The warmest heating setpoint in the schedule: the comfort target, not a setback.
            float comfort = float.MinValue;
            foreach (SetpointWindow window in archetype.Schedule.Windows)
            {
                comfort = Math.Max(comfort, window.HeatingC);
            }

            _homeIndoorC[home] = comfort;
            _homeHvacMode[home] = HvacMode.Off;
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
    /// Per-home indoor air temperature, °C - the 1R1C model's state variable (1.3).
    /// </summary>
    public ReadOnlySpan<float> HomeIndoorC => _homeIndoorC;

    /// <summary>
    /// Per-home thermostat mode. This is hysteresis memory, not just an output: whether a home at
    /// 20.5 °C is heating depends on whether it was heating a moment ago.
    /// </summary>
    public ReadOnlySpan<HvacMode> HomeHvacMode => _homeHvacMode;

    /// <summary>
    /// Outdoor air temperature, °C, for the current step.
    /// <para>
    /// An engine with a weather source updates this at the start of the step. Scenarios and tests
    /// can supply it directly when constructing an engine without a source.
    /// </para>
    /// </summary>
    public float OutdoorC { get; set; }

    /// <summary>
    /// Irradiance input to the solar model, W/m², for the current step. Supplied the same way
    /// as <see cref="OutdoorC"/>.
    /// </summary>
    public float IrradianceWPerM2 { get; set; }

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

    /// <summary>Writable view of indoor temperature, for the engine.</summary>
    internal float[] HomeIndoorCWritable => _homeIndoorC;

    /// <summary>Writable view of thermostat mode, for the engine.</summary>
    internal HvacMode[] HomeHvacModeWritable => _homeHvacMode;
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
    private readonly bool[] _heating;
    private readonly double[] _remainingNeedKwh;

    /// <summary>Allocates state for one device table.</summary>
    /// <param name="table">The table this state shadows.</param>
    public DeviceState(DeviceTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        Kind = table.Kind;
        _powerKw = new float[table.Count];
        _stateOfChargeFraction = new float[table.Count];
        _temperatureC = new float[table.Count];
        _heating = new bool[table.Count];
        _remainingNeedKwh = table.Kind == DeviceKind.EvCharger ? new double[table.Count] : [];
    }

    /// <summary>The device kind, matching the table.</summary>
    public DeviceKind Kind { get; }

    /// <summary>Per-device power in kW. Decision 0001: positive draws, negative exports.</summary>
    public ReadOnlySpan<float> PowerKw => _powerKw;

    /// <summary>Per-device stored fraction, 0 to 1. Zero for devices that store nothing.</summary>
    public ReadOnlySpan<float> StateOfChargeFraction => _stateOfChargeFraction;

    /// <summary>Per-device relevant temperature in degrees Celsius (decision 0002).</summary>
    public ReadOnlySpan<float> TemperatureC => _temperatureC;

    /// <summary>
    /// Whether a thermostatic device's element is running. Hysteresis memory for the water
    /// heater's deadband, the same role <see cref="SimState.HomeHvacMode"/> plays for the home.
    /// </summary>
    public ReadOnlySpan<bool> Heating => _heating;

    /// <summary>
    /// Energy a device still owes, kWh. Used by the EV charger: the vehicle arrives needing a day's
    /// driving replaced and this counts down as it charges.
    /// <para>
    /// A column of its own rather than borrowing <see cref="StateOfChargeFraction"/>, which means
    /// something different - a battery's state of charge is a level, an EV's remaining need is a
    /// deficit against a deadline. Overloading one for the other is the kind of saving that reads
    /// fine until someone reports the wrong number.
    /// </para>
    /// </summary>
    public ReadOnlySpan<double> RemainingNeedKwh => _remainingNeedKwh;

    /// <summary>Number of devices.</summary>
    public int Count => _powerKw.Length;

    /// <inheritdoc cref="SimState.HomeNetKwWritable"/>
    internal float[] PowerKwWritable => _powerKw;

    /// <inheritdoc cref="SimState.HomeNetKwWritable"/>
    internal float[] StateOfChargeFractionWritable => _stateOfChargeFraction;

    /// <inheritdoc cref="SimState.HomeNetKwWritable"/>
    internal float[] TemperatureCWritable => _temperatureC;

    /// <summary>Writable view of the heating flag.</summary>
    internal bool[] HeatingWritable => _heating;

    /// <summary>Writable view of the remaining energy need.</summary>
    internal double[] RemainingNeedKwhWritable => _remainingNeedKwh;
}
