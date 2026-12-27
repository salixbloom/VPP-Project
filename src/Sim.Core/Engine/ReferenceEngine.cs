using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Devices;
using Sim.Core.Occupants;
using Sim.Core.Random;
using Sim.Core.Thermal;

namespace Sim.Core.Engine;

/// <summary>
/// The brute-force reference engine (<c>PLAN.md</c> 1.2). Steps every home every second, in a fixed
/// order, with no event queue and no cleverness.
/// <para>
/// Its job is to be <b>obviously correct rather than fast</b>. 1.14 builds an event-driven engine
/// and must be proven equivalent to this one, which only works if this one is simple enough to
/// trust by reading. So every step is a plain loop over a range.
/// </para>
/// <para>
/// <b>The step order is fixed and is a decision, not an implementation detail</b> - see record 0039
/// and <see cref="StepOrder"/>. Reordering changes results: a controller that chooses power before
/// weather is sampled sees last tick's weather, and dispatch applied before local control would be
/// overwritten by it.
/// </para>
/// </summary>
public sealed class ReferenceEngine
{
    /// <summary>
    /// The room a water heater stands in, °C. A constant rather than the home's indoor temperature:
    /// most tanks are in a garage or basement that the home's thermal model does not represent, and
    /// using the living-space temperature would understate standby loss in winter. A proper
    /// unconditioned-space temperature belongs with 1.8's weather model.
    /// </summary>
    private const float AmbientIndoorC = 15.0f;

    /// <summary>Outdoor temperature from which comfort heating is off, °C (55 °F).</summary>
    private const float WarmWeatherC = 12.8f;

    /// <summary>What homes still heat to in warm weather, °C (62 °F), so none falls below 60 °F.</summary>
    private const float WarmWeatherHeatingC = 16.7f;

    private readonly SimState _state;
    private readonly DeviceCommunications? _communications;
    private readonly IGridObserver? _gridObserver;
    private readonly IWeatherSource? _weather;
    private readonly ILocalSunlight? _localSunlight;
    private readonly GridBroadcasts? _broadcasts;
    private GridBroadcast _gridInput;
    private readonly bool _relaxHeatingInWarmWeather;
    private DeviceEventCalendar? _deviceCalendar;
    private readonly RegionPartition _partition;
    private readonly ParallelOptions _parallelOptions;
    private readonly Action<int> _stepRegion;
    private readonly ulong _seed;
    private readonly int _utcOffsetSeconds;
    private readonly int _thermostatWeekOffsetSeconds;
    private int _thermostatHourOfWeek;

    /// <summary>
    /// Per-device model parameters, built once at construction and indexed
    /// <c>[table][deviceIndex]</c>.
    /// <para>
    /// <b>Built once because the specs are immutable and rebuilding them per step allocated.</b>
    /// <c>BatterySpec</c> and friends are records - reference types - so every <c>with</c>
    /// expression in <see cref="DeviceSpecs"/> is a heap allocation. Calling them inside the step
    /// loop cost kilobytes per step and broke 1.2's zero-allocation property; the nameplates they
    /// are derived from never change, so there was never a reason to recompute them.
    /// </para>
    /// </summary>
    private readonly object?[][] _deviceSpecs;

    /// <summary>
    /// Per-home occupant-derived inputs for the current step, computed in step 2 and read by steps
    /// 3 and 5.
    /// <para>
    /// <b>Computed once because both steps need the same value and decision 0039 requires them to
    /// agree.</b> The first version of this wiring called <c>Occupancy.InternalGainKw</c> from
    /// control and again from integration, which doubled the occupancy work - roughly six Philox
    /// draws per home per step, twice - and took the kernel from 39 to 85 microseconds. Agreement
    /// was then a matter of both call sites happening to pass the same arguments; here it is
    /// structural, which is the stronger property as well as the faster one.
    /// </para>
    /// <para>
    /// Allocated once at construction, so there is no per-step allocation. Each region writes only
    /// its own home range, so there is no sharing between workers - the same property decision
    /// 0006's contiguous ranges give every other per-home array.
    /// </para>
    /// </summary>
    private readonly float[] _internalGainKw;
    private readonly double[] _hotWaterDrawKwh;

    /// <summary>
    /// Which homes actually have a hot-water tank, precomputed from the city's device tables.
    /// <para>
    /// Needed because internal gain and hot-water draw have different shapes: <b>every</b> home has
    /// a thermal model and therefore a gain, while only some have a tank. Filling the draw for
    /// every home - which the first version of step 2 did - computes a Gaussian-shaped profile and
    /// a random draw for homes that will never read it. On a city with no water heaters at all that
    /// is pure waste, and it showed up immediately as the kernel getting slower rather than faster.
    /// </para>
    /// </summary>
    private readonly bool[] _hasWaterHeater;

    private readonly bool _solarPanelsHeat;
    private readonly PowerCuts? _powerCuts;

    // Setpoints no home reaches, which keep heating and cooling off during a power cut.
    private static readonly SetpointWindow NoPower = new(0, HeatingC: -1000f, CoolingC: 1000f);

    /// <summary>Homes whose lights are their own device, and so are left out of their base load.</summary>
    private readonly bool[] _hasLighting;

    /// <summary>Whether anyone is home this step, from step 2.</summary>
    private readonly bool[] _occupied;

    /// <summary>How far each home's lighting day is shifted from the average, seconds.</summary>
    private readonly int[] _lightingShiftSeconds;

    /// <summary>This step's scaling of hot-water heat for the incoming water temperature.</summary>
    private double _hotWaterFactor = 1.0;

    /// <summary>
    /// Length of the step currently being computed. Set at the top of <see cref="Step"/> and read
    /// by the region kernel.
    /// <para>
    /// A field rather than a parameter because the kernel is invoked through a cached
    /// <see cref="Action{T}"/> - adding a parameter would mean a closure per tick, which is what
    /// the cached delegate exists to avoid. It is written once before <c>Parallel.For</c> starts
    /// and only read inside, so there is no race: the parallel phase has a happens-before edge on
    /// the write.
    /// </para>
    /// </summary>
    private int _stepSeconds = 1;

    /// <summary>Creates an engine over a state and a partition.</summary>
    /// <param name="state">The state to advance.</param>
    /// <param name="partition">
    /// How to divide the work. Defaults to one region per circuit (decision 0006).
    /// </param>
    /// <param name="maxDegreeOfParallelism">
    /// Thread cap. <c>PLAN.md</c> 1.2 requires identical results at 1, 2, 4 and N threads, so this
    /// exists to make that testable rather than to tune anything.
    /// </param>
    /// <param name="seed">
    /// Scenario seed for the engine generator (decision 0042). Every random draw is a pure function
    /// of this and the coordinate tuple, so two runs with the same seed are bit-identical.
    /// </param>
    /// <param name="utcOffsetSeconds">
    /// Local offset from UTC, for thermostat schedules and load profiles. Spokane standard time is
    /// -28800. Explicit because decision 0003 makes sim time UTC while people live by a wall clock.
    /// </param>
    /// <param name="communications">An optional device link attached to this run.</param>
    /// <param name="gridObserver">An optional receiver for completed grid roll-ups.</param>
    /// <param name="weather">Optional weather sampled once before any regions start.</param>
    /// <param name="epochDayUtc">Weekday of the UTC date used with the schedule offset. Defaults to Monday for undated runs.</param>
    /// <param name="broadcasts">Timed grid-wide inputs for enrolled batteries.</param>
    /// <param name="relaxHeatingInWarmWeather">
    /// Whether homes stop heating for comfort when it is mild outside (decision 0080).
    /// </param>
    /// <param name="solarPanelsHeat">Whether solar panels heat up in the sun and lose output (decision 0095).</param>
    public ReferenceEngine(
        SimState state,
        RegionPartition? partition = null,
        int maxDegreeOfParallelism = -1,
        ulong seed = 1,
        int utcOffsetSeconds = -8 * 3600,
        DeviceCommunications? communications = null,
        IGridObserver? gridObserver = null,
        IWeatherSource? weather = null,
        DayOfWeek epochDayUtc = DayOfWeek.Monday,
        GridBroadcasts? broadcasts = null,
        bool relaxHeatingInWarmWeather = false,
        bool solarPanelsHeat = false,
        PowerCuts? powerCuts = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (communications is not null && !ReferenceEquals(communications.State, state))
        {
            throw new ArgumentException("Communications must belong to this simulation state.", nameof(communications));
        }

        _communications = communications;
        _gridObserver = gridObserver;
        _weather = weather;
        _localSunlight = weather as ILocalSunlight;
        _broadcasts = broadcasts;
        _relaxHeatingInWarmWeather = relaxHeatingInWarmWeather;
        _solarPanelsHeat = solarPanelsHeat;
        _powerCuts = powerCuts;
        _seed = seed;
        _utcOffsetSeconds = utcOffsetSeconds;
        if ((uint)epochDayUtc > (uint)DayOfWeek.Saturday)
        {
            throw new ArgumentOutOfRangeException(nameof(epochDayUtc));
        }

        _thermostatWeekOffsetSeconds = (((int)epochDayUtc + 6) % 7) * ThermostatSchedule.SecondsPerDay;
        _state = state;
        _partition = partition ?? RegionPartition.PerCircuit(state.City);
        _partition.Validate(state.City);

        _parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
        };

        _internalGainKw = new float[state.City.HomeCount];
        _hotWaterDrawKwh = new double[state.City.HomeCount];
        _hasWaterHeater = new bool[state.City.HomeCount];

        _hasLighting = new bool[state.City.HomeCount];
        _occupied = new bool[state.City.HomeCount];
        _lightingShiftSeconds = new int[state.City.HomeCount];

        foreach (DeviceTable table in state.City.Devices)
        {
            if (table.Kind == DeviceKind.WaterHeater)
            {
                foreach (int home in table.HomeIndices)
                {
                    _hasWaterHeater[home] = true;
                }
            }
            else if (table.Kind == DeviceKind.Lighting)
            {
                foreach (int home in table.HomeIndices)
                {
                    _hasLighting[home] = true;
                    _lightingShiftSeconds[home] = (int)(Lighting.MaxShiftSeconds * SimRandom.UnitNoise(
                        seed, state.City.HomeIds[home], DrawPurpose.LightingShift, simTimeSeconds: 0, drawIndex: 0));
                }
            }
        }

        // Device model parameters, derived from immutable nameplates, so once is enough.
        _deviceSpecs = new object?[state.City.Devices.Count][];
        for (int t = 0; t < state.City.Devices.Count; t++)
        {
            DeviceTable table = state.City.Devices[t];
            object?[] specs = new object?[table.Count];

            for (int i = 0; i < table.Count; i++)
            {
                specs[i] = table.Kind switch
                {
                    DeviceKind.Battery => DeviceSpecs.Battery(table, i),
                    DeviceKind.EvCharger => DeviceSpecs.EvCharger(table, i),
                    DeviceKind.SolarPv => DeviceSpecs.SolarPv(table, i),
                    DeviceKind.WaterHeater => DeviceSpecs.WaterHeater(table, i, seed, state.City.HomeIds[table.HomeIndices[i]]),
                    _ => null,
                };
            }

            _deviceSpecs[t] = specs;
        }

        // The delegate is created ONCE, here, not per tick. A lambda written inline at the
        // Parallel.For call site would allocate a closure every step, which is exactly what
        // PLAN.md 1.2's zero-allocation requirement forbids. It captures only `this`.
        _stepRegion = StepRegion;
    }

    /// <summary>The state this engine advances.</summary>
    public SimState State => _state;

    /// <summary>The partition in use.</summary>
    public RegionPartition Partition => _partition;

    /// <summary>
    /// Advances the simulation by one step.
    /// <para>
    /// Decision 0004 fixes the reference step at 1 s. The duration is a parameter rather than a
    /// constant only so that energy integration in 1.3+ has something to multiply by; passing
    /// anything other than 1 at this stage is not supported behaviour.
    /// </para>
    /// </summary>
    /// <param name="stepSeconds">Step length in simulated seconds. Decision 0004: 1.</param>
    /// <exception cref="ArgumentOutOfRangeException">The step is not positive.</exception>
    public void Step(int stepSeconds = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);

        if (_communications is not null && stepSeconds != 1)
        {
            throw new ArgumentOutOfRangeException(nameof(stepSeconds), "Device communications use the one-second reference step.");
        }

        long endSeconds = checked(_state.SimTimeSeconds + stepSeconds);
        BeginStep(stepSeconds);

        // Steps 2-6 per region, in parallel. Each region writes only its own home range and its own
        // transformer slots, so there are no locks and no false sharing (decision 0006).
        if (_partition.RegionCount == 1 || _parallelOptions.MaxDegreeOfParallelism == 1)
        {
            // Single region or single thread: skip Parallel.For entirely. Not an optimisation -
            // Parallel.For allocates, and the tests that assert determinism at one thread should
            // exercise the same arithmetic without that noise.
            for (int region = 0; region < _partition.RegionCount; region++)
            {
                _stepRegion(region);
            }
        }
        else
        {
            Parallel.For(0, _partition.RegionCount, _parallelOptions, _stepRegion);
        }

        // Step 7 continues: circuits and substations are rolled up SERIALLY, in index order.
        //
        // This is the single most important line in the file for determinism. Floating-point
        // addition is not associative, so summing the same values in a different order gives a
        // different result - and the order workers finish in is not reproducible. Doing the
        // cross-region roll-up here, in a fixed order, is what makes the totals identical at any
        // thread count and under any partition. Accumulating circuit totals inside the parallel
        // phase would be faster and would quietly break both properties 1.2 asks for.
        CompleteStep(endSeconds);
    }

    internal void BeginStep(int stepSeconds)
    {
        // Publish shared inputs before the workers advance any households.
        _stepSeconds = stepSeconds;
        SampleWeather();
        if (_state.SimTimeSeconds == 0)
        {
            StartTanks();
            if (_solarPanelsHeat)
            {
                StartPanelsAtOutdoorTemperature();
            }
        }

        _hotWaterFactor = MunicipalWater.DrawFactor(_state.OutdoorC, WaterHeaterSpec.Resistance.SetpointC);
        _gridInput = _broadcasts?.At(_state.SimTimeSeconds) ?? default;
        _deviceCalendar?.BeginStep(_gridInput);
        if (!_state.City.Thermostats.IsEmpty)
        {
            const int WeekSeconds = 7 * ThermostatSchedule.SecondsPerDay;
            long secondOfWeek = (_state.SimTimeSeconds % WeekSeconds + _utcOffsetSeconds + _thermostatWeekOffsetSeconds) % WeekSeconds;
            _thermostatHourOfWeek = (int)((secondOfWeek + WeekSeconds) % WeekSeconds) / 3600;
        }

        _communications?.BeforeStep(_state.SimTimeSeconds, _deviceSpecs);
    }

    private void StartTanks()
    {
        for (int t = 0; t < _state.City.Devices.Count; t++)
        {
            DeviceTable table = _state.City.Devices[t];
            if (table.Kind != DeviceKind.WaterHeater)
            {
                continue;
            }

            float[] tanks = _state.DevicesWritable[t].TemperatureCWritable;
            for (int i = 0; i < table.Count; i++)
            {
                // A temperature that is already set stands.
                if (tanks[i] <= 0f)
                {
                    tanks[i] = DeviceSpecs.StartingTankC(
                        (WaterHeaterSpec)_deviceSpecs[t][i]!, _seed, _state.City.HomeIds[table.HomeIndices[i]]);
                }
            }
        }
    }

    private void StartPanelsAtOutdoorTemperature()
    {
        foreach (DeviceState device in _state.DevicesWritable)
        {
            if (device.Kind == DeviceKind.SolarPv)
            {
                Array.Fill(device.TemperatureCWritable, _state.OutdoorC);
            }
        }
    }

    /// <summary>Sunlight on one home's panels, after any clouds over it, W/m².</summary>
    private float SunlightAt(int home) =>
        _state.IrradianceWPerM2 * (_localSunlight?.SunFraction(home, _state.SimTimeSeconds) ?? 1f);

    /// <summary>Whether the last step cut or restored power anywhere.</summary>
    internal bool PowerCutsChanged { get; private set; }

    internal void CompleteStep(long endSeconds)
    {
        RollUpCircuitsAndSubstations();

        // Step 8.
        _gridObserver?.Observe(endSeconds, _stepSeconds, _state.TransformerNetKw,
            _state.CircuitNetKw, _state.SubstationNetKw);
        PowerCutsChanged = _powerCuts?.Update(_state.TransformerNetKw, _state.CircuitNetKw, endSeconds, _stepSeconds) ?? false;

        _state.SimTimeSeconds = endSeconds;
        _communications?.AfterStep(endSeconds);
        // The host observes this completed boundary and selects reports for step 9.
    }

    /// <summary>Advances several steps.</summary>
    /// <param name="stepCount">How many steps.</param>
    /// <param name="stepSeconds">Length of each step.</param>
    public void Run(int stepCount, int stepSeconds = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepCount);

        for (int i = 0; i < stepCount; i++)
        {
            Step(stepSeconds);
        }
    }

    /// <summary>
    /// Steps one region through the per-home part of the order: steps 2 to 6, plus the
    /// per-transformer half of step 7.
    /// </summary>
    private void StepRegion(int region)
    {
        _deviceCalendar?.RefreshOccupants(region);
        AdvanceHomes(_partition.HomeRanges[region]);
        AggregateTransformers(_partition.TransformerRanges[region]);
    }

    internal DeviceEventCalendar ScheduleDeviceControls() =>
        _deviceCalendar = new DeviceEventCalendar(_state, _partition, _seed, _utcOffsetSeconds);

    internal void AdvanceHomes(RegionRange homes)
    {
        RaiseOccupantEvents(homes);
        ChooseLocalDevicePower(homes);
        ApplyDispatchOverrides(homes);
        CutPower(homes);
        IntegratePhysics(homes);
        ComputeHomeNetLoad(homes);
    }

    /// <summary>Step 1. Sets the shared weather inputs before occupants, control and physics.</summary>
    private void SampleWeather()
    {
        if (_weather is not null)
        {
            WeatherSample conditions = _weather.Sample(_state.SimTimeSeconds);
            _state.OutdoorC = conditions.OutdoorC;
            _state.IrradianceWPerM2 = conditions.IrradianceWPerM2;
        }
    }

    /// <summary>
    /// Step 2. <b>Implemented.</b> Occupant state for this step: whether each household is home,
    /// which decides internal gains, hot-water draws and whether its vehicle is plugged in.
    /// <para>
    /// Schedules are derived from seed, home ID and local day. Only the current step's internal
    /// gains and hot-water draws are cached, so control and integration use the same inputs.
    /// </para>
    /// </summary>
    /// <param name="homes">The region's home range.</param>
    private void RaiseOccupantEvents(RegionRange homes)
    {
        ReadOnlySpan<int> scheduleIndex = _state.City.HomeScheduleIndex;
        ReadOnlySpan<uint> homeIds = _state.City.HomeIds;
        ReadOnlySpan<OccupancyProfile> profiles = OccupancyProfile.All;

        long simTime = _state.SimTimeSeconds;

        for (int home = homes.Start; home < homes.End; home++)
        {
            OccupancyProfile profile = profiles[scheduleIndex[home]];
            uint homeId = homeIds[home];

            // Asked once, here. IsHome is the expensive part - it resolves vacations and today's
            // away window - and both consumers need the same answer.
            bool atHome = _deviceCalendar?.AtHome(home) ?? Occupancy.IsHome(_seed, homeId, profile, simTime, _utcOffsetSeconds);

            _occupied[home] = atHome;
            _internalGainKw[home] = atHome ? profile.OccupiedGainKw : 0f;

            // Only for homes that have a tank to draw from. See _hasWaterHeater.
            _hotWaterDrawKwh[home] = atHome && _hasWaterHeater[home]
                ? _hotWaterFactor * Occupancy.OccupiedHotWaterDrawKwh(
                    _seed, homeId, profile, simTime, _utcOffsetSeconds, _stepSeconds)
                : 0.0;
        }
    }

    /// <summary>
    /// Step 3. Chooses device power from current conditions and occupant inputs.
    /// Each device's local controller chooses its power for this step, using only what is known at
    /// the start of the step (decision 0039).
    /// <para>
    /// <b>The battery runs last, in a second pass.</b> Self-consumption is defined against the
    /// home's net load <i>excluding</i> the battery, so it cannot be decided until every other
    /// device has chosen. Running it in the same pass would make the answer depend on the order
    /// device tables happen to appear in the city file, which is exactly the kind of hidden
    /// ordering dependence decision 0008 and 0039 exist to eliminate.
    /// </para>
    /// </summary>
    private void ChooseLocalDevicePower(RegionRange homes)
    {
        IReadOnlyList<DeviceTable> tables = _state.City.Devices;
        DeviceState[] states = _state.DevicesWritable;

        ReadOnlySpan<HomeArchetype> archetypes = HomeArchetype.All;
        ReadOnlySpan<int> archetypeIndex = _state.City.HomeArchetypeIndex;
        ReadOnlySpan<int> scheduleIndex = _state.City.HomeScheduleIndex;
        ReadOnlySpan<uint> homeIds = _state.City.HomeIds;
        ReadOnlySpan<float> indoorC = _state.HomeIndoorC;
        ReadOnlySpan<HvacMode> modes = _state.HomeHvacMode;

        long simTime = _state.SimTimeSeconds;
        float outdoorC = _state.OutdoorC;
        int secondOfDay = ThermostatSchedule.LocalSecondOfDay(simTime, _utcOffsetSeconds);

        // --- Pass one: every device except the battery. ---
        for (int t = 0; t < tables.Count; t++)
        {
            DeviceTable table = tables[t];

            if (table.Kind == DeviceKind.Battery)
            {
                continue;
            }

            ReadOnlySpan<int> homeIndices = table.HomeIndices;
            float[] power = states[t].PowerKwWritable;

            for (int i = LowerBound(homeIndices, homes.Start); i < homeIndices.Length; i++)
            {
                int home = homeIndices[i];

                if (home < homes.Start)
                {
                    continue;
                }

                if (home >= homes.End)
                {
                    break;
                }

                HomeArchetype archetype = archetypes[archetypeIndex[home]];

                power[i] = table.Kind switch
                {
                    DeviceKind.BaseLoad => BaseLoadPowerKw(archetype, homeIds[home], simTime, _hasLighting[home]),
                    DeviceKind.Lighting => Lighting.PowerKw(
                        secondOfDay, _lightingShiftSeconds[home], _occupied[home]),
                    DeviceKind.HeatPump => HvacPowerKw(
                        home,
                        archetype,
                        indoorC[home],
                        modes[home],
                        outdoorC,
                        simTime,
                        _internalGainKw[home]),
                    DeviceKind.SolarPv => SolarPv.Output(
                        (SolarPvSpec)_deviceSpecs[t][i]!,
                        SunlightAt(home),
                        panelC: _solarPanelsHeat ? states[t].TemperatureC[i] : SolarPanelHeat.RatedAtC).PowerKw,
                    DeviceKind.WaterHeater => WaterHeaterPowerKw(
                        (WaterHeaterSpec)_deviceSpecs[t][i]!,
                        states[t],
                        i,
                        _hotWaterDrawKwh[home]),

                    DeviceKind.EvCharger => ScheduledEvChargerPowerKw(t, i, home,
                        (EvChargerSpec)_deviceSpecs[t][i]!,
                        states[t], homeIds[home], scheduleIndex[home], simTime),

                    // Unspecified is not a real device.
                    _ => 0f,
                };
            }
        }

        // --- Pass two: the battery, which needs the rest of the home's load. ---
        ChooseBatteryPower(homes);
    }

    /// <summary>
    /// A home's non-flexible appliance load, with its noise drawn from the engine generator
    /// (decision 0042) on the <see cref="DrawPurpose.BaseLoadNoise"/> purpose.
    /// </summary>
    /// <param name="archetype">The home's archetype, carrying its daily energy and profile.</param>
    /// <param name="homeId">The home's external id - the generator's home coordinate.</param>
    /// <param name="simTime">Sim time at the start of the step.</param>
    /// <param name="lightsSeparate">Whether the home's lights are a device of their own.</param>
    /// <returns>Base load, kW.</returns>
    private float BaseLoadPowerKw(HomeArchetype archetype, uint homeId, long simTime, bool lightsSeparate)
    {
        int secondOfDay = ThermostatSchedule.LocalSecondOfDay(simTime, _utcOffsetSeconds);

        float noise = SimRandom.UnitNoise(
            _seed, homeId, DrawPurpose.BaseLoadNoise, simTime, drawIndex: 0);

        return BaseLoad.PowerKw(
            BaseLoadProfile.TypicalResidential,
            archetype.BaseLoadDailyKwh - (lightsSeparate ? Lighting.DailyKwh : 0.0),
            secondOfDay,
            noise);
    }

    /// <summary>
    /// The electrical draw a home's HVAC will take this step, given the thermostat decision the
    /// integration step will repeat.
    /// <para>
    /// Control is evaluated here and the <i>same</i> decision is re-derived in step 5 from the same
    /// start-of-step inputs, so the two agree by construction. Caching it in a per-home array would
    /// be faster and would add a state value whose only job is to carry information between two
    /// steps of the same tick - 1.15 can make that trade once there is a measurement to justify it.
    /// </para>
    /// </summary>
    /// <param name="archetype">The home's archetype.</param>
    /// <param name="home">Home ordinal used to select its thermostat.</param>
    /// <param name="indoorC">Indoor temperature at the start of the step.</param>
    /// <param name="mode">Thermostat mode carried from the previous step.</param>
    /// <param name="outdoorC">Outdoor temperature.</param>
    /// <param name="simTime">Sim time at the start of the step.</param>
    /// <param name="internalGainKw">Heat added by occupants.</param>
    /// <returns>Electrical draw, kW.</returns>
    private float HvacPowerKw(
        int home,
        HomeArchetype archetype,
        float indoorC,
        HvacMode mode,
        float outdoorC,
        long simTime,
        float internalGainKw)
    {
        if (_deviceCalendar is not null)
        {
            return _deviceCalendar.ThermalAt(home, ThermostatAt(home, archetype, simTime), internalGainKw).Output.ElectricalKw;
        }

        HomeThermalResult result = HomeThermalStep.Step(
            archetype,
            indoorC,
            mode,
            outdoorC,
            internalGainKw,
            ThermostatAt(home, archetype, simTime),
            _stepSeconds);

        return result.Hvac.ElectricalKw;
    }

    private SetpointWindow ThermostatAt(int home, HomeArchetype archetype, long simTime)
    {
        if (_powerCuts?.IsOut(home) == true)
        {
            return NoPower;
        }

        City city = _state.City;
        SetpointWindow setpoints = city.Thermostats.IsEmpty
            ? archetype.Schedule.At(simTime, _utcOffsetSeconds)
            : city.Thermostats[city.HomeThermostatIndex[home]].At(_thermostatHourOfWeek);
        return _relaxHeatingInWarmWeather && _state.OutdoorC >= WarmWeatherC
            ? setpoints with { HeatingC = Math.Min(setpoints.HeatingC, WarmWeatherHeatingC) }
            : setpoints;
    }

    private float ScheduledEvChargerPowerKw(int table, int row, int home, EvChargerSpec spec, DeviceState state,
        uint id, int scheduleIndex, long now)
    {
        if (_deviceCalendar is not null && _deviceCalendar.TryEvPower(table, row, spec, state.RemainingNeedKwh[row], out float cachedPower))
        {
            return cachedPower;
        }

        float power = EvChargerPowerKw(spec, state, row, id, scheduleIndex, now);
        _deviceCalendar?.RememberEv(home, table, row, spec, power, state.RemainingNeedKwh[row]);
        return power;
    }

    /// <summary>
    /// An EV charger's draw this step, from its vehicle's session.
    /// <para>
    /// The session is derived rather than stored: the vehicle is plugged in from the household's
    /// return until its next departure, and the need is a day's driving. The one piece of state is
    /// the remaining need, which is reset on the step the vehicle arrives and counted down as it
    /// charges - the arrival is detected by the return time falling inside this step rather than by
    /// comparing against a previous occupancy flag, so it stays a function of sim time.
    /// </para>
    /// </summary>
    /// <param name="spec">The charger's nameplate parameters.</param>
    /// <param name="state">The charger table's per-tick state.</param>
    /// <param name="index">Row within the table.</param>
    /// <param name="homeId">The home's external id.</param>
    /// <param name="scheduleIndex">Index into <see cref="OccupancyProfile.All"/>.</param>
    /// <param name="simTime">Sim time at the start of the step.</param>
    /// <returns>Metered draw, kW.</returns>
    private float EvChargerPowerKw(
        EvChargerSpec spec, DeviceState state, int index, uint homeId, int scheduleIndex, long simTime)
    {
        OccupancyProfile profile = OccupancyProfile.All[scheduleIndex];

        long day = Occupancy.LocalDay(simTime, _utcOffsetSeconds);
        if (!profile.AwayDuringDay)
        {
            return 0f;
        }

        if (Occupancy.IsOnVacation(_seed, homeId, profile, day))
        {
            // The car is away with the household.
            return 0f;
        }

        long dayStart = (day * Occupancy.SecondsPerDay) - _utcOffsetSeconds;
        long departure = dayStart + Occupancy.DepartureSecond(_seed, homeId, profile, day);
        long arrival;
        if (simTime < departure)
        {
            if (state.RemainingNeedKwh[index] <= 0.0 ||
                Occupancy.IsOnVacation(_seed, homeId, profile, day - 1))
            {
                return 0f;
            }

            arrival = dayStart - Occupancy.SecondsPerDay +
                Occupancy.ReturnSecond(_seed, homeId, profile, day - 1);
        }
        else
        {
            arrival = dayStart + Occupancy.ReturnSecond(_seed, homeId, profile, day);
            if (arrival >= simTime + _stepSeconds)
            {
                return 0f;
            }

            long nextDayStart = dayStart + Occupancy.SecondsPerDay;
            departure = Occupancy.IsOnVacation(_seed, homeId, profile, day + 1)
                ? nextDayStart
                : nextDayStart + Occupancy.DepartureSecond(_seed, homeId, profile, day + 1);
        }

        // An arrival opens a new session. Charging itself is applied in step 5 using final power.
        if (arrival >= simTime)
        {
            state.RemainingNeedKwhWritable[index] = profile.DailyDrivingKwh;
        }

        long activeStart = Math.Max(simTime, arrival);
        long activeSeconds = Math.Min(simTime + _stepSeconds, departure) - activeStart;
        EvSession session = new(arrival, departure, profile.DailyDrivingKwh);
        EvChargeResult result = EvCharger.Step(
            spec, session, state.RemainingNeedKwh[index], activeStart, activeSeconds);

        return (float)((double)result.PowerKw * activeSeconds / _stepSeconds);
    }

    /// <summary>
    /// A water heater's draw this step, from its tank temperature.
    /// </summary>
    /// <param name="spec">The heater's precomputed parameters.</param>
    /// <param name="state">That table's per-tick state.</param>
    /// <param name="index">Row within the table.</param>
    /// <param name="drawKwh">Heat drawn by hot-water use this step, from 1.6's occupants.</param>
    /// <returns>Electrical draw, kW.</returns>
    private float WaterHeaterPowerKw(
        WaterHeaterSpec spec, DeviceState state, int index, double drawKwh)
    {
        // Tank temperature lives in the device state's TemperatureC column.
        float tankC = state.TemperatureC[index];
        WaterHeaterResult result = WaterHeater.Step(
            spec,
            tankC,
            state.HeatingWritable[index],
            ambientC: AmbientIndoorC,
            drawKwh,
            _stepSeconds);

        return result.PowerKw;
    }

    /// <summary>
    /// The battery's power, decided after every other device so self-consumption can see the
    /// home's net load.
    /// </summary>
    /// <param name="homes">The region's home range.</param>
    private void ChooseBatteryPower(RegionRange homes)
    {
        IReadOnlyList<DeviceTable> tables = _state.City.Devices;
        DeviceState[] states = _state.DevicesWritable;

        int batteryTable = -1;
        for (int t = 0; t < tables.Count; t++)
        {
            if (tables[t].Kind == DeviceKind.Battery)
            {
                batteryTable = t;
                break;
            }
        }

        if (batteryTable < 0)
        {
            return;
        }

        // The home's load excluding the battery, which is what self-consumption is defined
        // against. Summed here rather than reusing step 6's result, because step 6 has not run yet
        // and running it twice would be the only alternative.
        Span<float> netBeforeBattery = homes.Count <= 1024
            ? stackalloc float[homes.Count]
            : new float[homes.Count];

        netBeforeBattery.Clear();

        for (int t = 0; t < tables.Count; t++)
        {
            if (t == batteryTable)
            {
                continue;
            }

            ReadOnlySpan<int> homeIndices = tables[t].HomeIndices;
            ReadOnlySpan<float> power = states[t].PowerKw;

            for (int i = LowerBound(homeIndices, homes.Start); i < homeIndices.Length; i++)
            {
                int home = homeIndices[i];

                if (home < homes.Start)
                {
                    continue;
                }

                if (home >= homes.End)
                {
                    break;
                }

                netBeforeBattery[home - homes.Start] += power[i];
            }
        }

        DeviceTable batteries = tables[batteryTable];
        ReadOnlySpan<int> batteryHomes = batteries.HomeIndices;
        float[] batteryPower = states[batteryTable].PowerKwWritable;
        ReadOnlySpan<float> charge = states[batteryTable].StateOfChargeFraction;

        for (int i = LowerBound(batteryHomes, homes.Start); i < batteryHomes.Length; i++)
        {
            int home = batteryHomes[i];

            if (home < homes.Start)
            {
                continue;
            }

            if (home >= homes.End)
            {
                break;
            }

            BatterySpec spec = (BatterySpec)_deviceSpecs[batteryTable][i]!;
            double storedKwh = charge[i] * spec.CapacityKwh;

            float request = Devices.Battery.Request(spec, storedKwh, BatteryMode.SelfConsumption,
                netBeforeBattery[home - homes.Start], dispatchKw: 0f);
            if (batteries.Enrolled[i] && _broadcasts is not null)
            {
                double target = (_gridInput.BatteryTargetKw ?? request)
                    + ((double)_broadcasts.FrequencyGainKw * _gridInput.FrequencyDeviation);
                request = (float)Math.Clamp(target, -spec.MaxDischargeKw, spec.MaxChargeKw);
            }

            batteryPower[i] = _deviceCalendar is not null
                && _deviceCalendar.IsBatteryInsideLimits(batteryTable, i, spec, charge[i])
                ? request == 0f ? 0f : Math.Clamp(request, -spec.MaxDischargeKw, spec.MaxChargeKw)
                : Devices.Battery.Apply(spec, storedKwh, request, _stepSeconds).PowerKw;
        }
    }

    /// <summary>Applies admitted battery requests and ramps before physics integrates their power.</summary>
    private void ApplyDispatchOverrides(RegionRange homes)
    {
        if (_communications is not { HasDispatch: true } communications)
        {
            return;
        }

        long now = _state.SimTimeSeconds;
        IReadOnlyList<DeviceTable> tables = _state.City.Devices;
        for (int tableIndex = 0; tableIndex < tables.Count; tableIndex++)
        {
            DeviceTable table = tables[tableIndex];
            if (table.Kind != DeviceKind.Battery)
            {
                continue;
            }

            ReadOnlySpan<int> batteryHomes = table.HomeIndices;
            float[] power = _state.DevicesWritable[tableIndex].PowerKwWritable;
            for (int row = LowerBound(batteryHomes, homes.Start); row < batteryHomes.Length; row++)
            {
                int home = batteryHomes[row];
                if (home >= homes.End)
                {
                    break;
                }

                if (home >= homes.Start)
                {
                    power[row] = communications.OverridePower(tableIndex, row, now, power[row]);
                }
            }
        }
    }

    /// <summary>
    /// Switches off everything in homes without power (decision 0096). That includes solar panels and batteries,
    /// whose inverters shut down when the grid does.
    /// </summary>
    private void CutPower(RegionRange homes)
    {
        if (_powerCuts is not { HomesOut: > 0 } cuts)
        {
            return;
        }

        IReadOnlyList<DeviceTable> tables = _state.City.Devices;
        for (int t = 0; t < tables.Count; t++)
        {
            ReadOnlySpan<int> homeIndices = tables[t].HomeIndices;
            float[] power = _state.DevicesWritable[t].PowerKwWritable;
            for (int row = LowerBound(homeIndices, homes.Start); row < homeIndices.Length && homeIndices[row] < homes.End; row++)
            {
                if (cuts.IsOut(homeIndices[row]))
                {
                    power[row] = 0f;
                }
            }
        }
    }

    /// <summary>
    /// Step 5. Advances indoor temperature and device state using the current step's inputs.
    /// <para>
    /// Integration reads the <i>same</i> start-of-step inputs that control did, so the two cannot
    /// disagree. That is decision 0039's rule - inputs are fixed across a step - applied to the one
    /// place where it would be easy to break by reading a value step 3 has already updated.
    /// </para>
    /// </summary>
    /// <param name="homes">The region's home range.</param>
    private void IntegratePhysics(RegionRange homes)
    {
        IntegrateThermal(homes);
        IntegrateDeviceState(homes);
    }

    /// <summary>Advances indoor temperature and thermostat mode for every home in the region.</summary>
    /// <param name="homes">The region's home range.</param>
    private void IntegrateThermal(RegionRange homes)
    {
        ReadOnlySpan<HomeArchetype> archetypes = HomeArchetype.All;
        ReadOnlySpan<int> archetypeIndex = _state.City.HomeArchetypeIndex;
        float[] indoorC = _state.HomeIndoorCWritable;
        HvacMode[] modes = _state.HomeHvacModeWritable;

        long simTime = _state.SimTimeSeconds;
        float outdoorC = _state.OutdoorC;

        for (int home = homes.Start; home < homes.End; home++)
        {
            HomeArchetype archetype = archetypes[archetypeIndex[home]];

            if (_deviceCalendar is not null)
            {
                DeviceEventCalendar.ThermalInterval interval = _deviceCalendar.ThermalAt(
                    home, ThermostatAt(home, archetype, simTime), _internalGainKw[home]);
                indoorC[home] = ThermalModel.AdvanceWithConstantInputs(indoorC[home], interval.SteadyC, interval.Decay);
                modes[home] = interval.Mode;
                continue;
            }

            // The SAME internal gain control saw. Passing zero here while step 3 passed the real
            // figure would make the two disagree about the home - decision 0039's rule that inputs
            // are fixed across a step, broken in the one place it is easiest to break, and the
            // symptom would be an energy balance that never quite closes.
            HomeThermalResult result = HomeThermalStep.Step(
                archetype,
                indoorC[home],
                modes[home],
                outdoorC,
                _internalGainKw[home],
                ThermostatAt(home, archetype, simTime),
                _stepSeconds);

            indoorC[home] = result.IndoorC;
            modes[home] = result.Mode;
        }
    }

    /// <summary>Advances battery charge, EV charging need, and water-heater tank and solar panel temperature.</summary>
    /// <param name="homes">The region's home range.</param>
    private void IntegrateDeviceState(RegionRange homes)
    {
        IReadOnlyList<DeviceTable> tables = _state.City.Devices;
        DeviceState[] states = _state.DevicesWritable;

        for (int t = 0; t < tables.Count; t++)
        {
            DeviceTable table = tables[t];

            if (table.Kind is not (DeviceKind.Battery or DeviceKind.WaterHeater or DeviceKind.EvCharger)
                && !(table.Kind == DeviceKind.SolarPv && _solarPanelsHeat))
            {
                continue;
            }

            ReadOnlySpan<int> homeIndices = table.HomeIndices;
            DeviceState state = states[t];

            for (int i = LowerBound(homeIndices, homes.Start); i < homeIndices.Length; i++)
            {
                int home = homeIndices[i];

                if (home < homes.Start)
                {
                    continue;
                }

                if (home >= homes.End)
                {
                    break;
                }

                if (table.Kind == DeviceKind.Battery)
                {
                    IntegrateBattery((BatterySpec)_deviceSpecs[t][i]!, state, t, i);
                }
                else if (table.Kind == DeviceKind.WaterHeater)
                {
                    IntegrateWaterHeater(
                        (WaterHeaterSpec)_deviceSpecs[t][i]!,
                        state,
                        i,
                        _hotWaterDrawKwh[home],
                        powered: _powerCuts?.IsOut(home) != true);
                }
                else if (table.Kind == DeviceKind.SolarPv)
                {
                    state.TemperatureCWritable[i] = SolarPanelHeat.Advance(
                        state.TemperatureC[i], _state.OutdoorC, SunlightAt(home), _stepSeconds);
                }
                else
                {
                    EvChargerSpec spec = (EvChargerSpec)_deviceSpecs[t][i]!;
                    double deliveredKwh = Math.Max(0f, state.PowerKw[i]) *
                        (_stepSeconds / 3600.0) * spec.ChargeEfficiency;
                    double[] need = state.RemainingNeedKwhWritable;
                    need[i] = Math.Max(0.0, need[i] - deliveredKwh);
                }
            }
        }
    }

    /// <summary>Applies one step of charge or discharge to a battery's state of charge.</summary>
    /// <param name="spec">The battery's precomputed parameters.</param>
    /// <param name="state">That table's per-tick state.</param>
    /// <param name="tableIndex">The battery table within the city.</param>
    /// <param name="index">Row within the table.</param>
    private void IntegrateBattery(BatterySpec spec, DeviceState state, int tableIndex, int index)
    {
        if (spec.CapacityKwh <= 0.0)
        {
            return;
        }

        double storedKwh = state.StateOfChargeFractionWritable[index] * spec.CapacityKwh;

        BatteryResult result = Devices.Battery.Apply(
            spec, storedKwh, state.PowerKw[index], _stepSeconds);

        state.StateOfChargeFractionWritable[index] =
            (float)(result.StoredKwh / spec.CapacityKwh);

        // The applied power is authoritative: an energy limit can curtail what step 3 asked for,
        // and leaving the requested figure in place would make the home's net load disagree with
        // the energy actually moved - a conservation break that step 6 would then propagate all
        // the way to the substation.
        state.PowerKwWritable[index] = result.PowerKw;
        _communications?.RecordBatteryPower(tableIndex, index, result.PowerKw);
    }

    /// <summary>Applies one step of heating or standing loss to a tank.</summary>
    /// <param name="spec">The heater's precomputed parameters.</param>
    /// <param name="state">That table's per-tick state.</param>
    /// <param name="index">Row within the table.</param>
    /// <param name="drawKwh">The same draw control saw, per decision 0039.</param>
    private void IntegrateWaterHeater(
        WaterHeaterSpec spec, DeviceState state, int index, double drawKwh, bool powered)
    {
        float tankC = state.TemperatureC[index];
        WaterHeaterResult result = WaterHeater.Step(
            spec,
            tankC,
            state.HeatingWritable[index],
            ambientC: AmbientIndoorC,
            drawKwh,
            _stepSeconds,
            allowHeating: powered);

        state.TemperatureCWritable[index] = result.TankC;
        state.HeatingWritable[index] = result.Heating;
        state.PowerKwWritable[index] = result.PowerKw;
    }

    /// <summary>
    /// Step 6. <b>Implemented.</b> A home's net load is the signed sum of its devices' power
    /// (decision 0001: positive draws, negative exports).
    /// <para>
    /// Walks the device tables rather than the homes, which is the point of the struct-of-arrays
    /// layout: each table is a tight sweep with no branch on device type. The home array is zeroed
    /// first because this is a sum, not an assignment, and last tick's value must not survive.
    /// </para>
    /// </summary>
    private void ComputeHomeNetLoad(RegionRange homes)
    {
        float[] netKw = _state.HomeNetKwWritable;

        for (int home = homes.Start; home < homes.End; home++)
        {
            netKw[home] = 0f;
        }

        IReadOnlyList<DeviceTable> tables = _state.City.Devices;
        DeviceState[] states = _state.DevicesWritable;

        for (int t = 0; t < tables.Count; t++)
        {
            DeviceTable table = tables[t];
            ReadOnlySpan<int> homeIndices = table.HomeIndices;
            ReadOnlySpan<float> power = states[t].PowerKw;

            // Home indices ascend, so only the device rows in this home range contribute.
            for (int i = LowerBound(homeIndices, homes.Start); i < homeIndices.Length; i++)
            {
                int home = homeIndices[i];

                if (home < homes.Start)
                {
                    continue;
                }

                if (home >= homes.End)
                {
                    break;
                }

                netKw[home] += power[i];
            }
        }
    }

    /// <summary>
    /// Step 7, first half. <b>Implemented.</b> Each transformer total is the sum of its homes.
    /// <para>
    /// Accumulated in <see cref="double"/> per decision 0007. Summed over the transformer's own
    /// contiguous home range, in index order, so the result does not depend on the partition.
    /// </para>
    /// </summary>
    internal void AggregateTransformers(RegionRange transformers)
    {
        double[] transformerNetKw = _state.TransformerNetKwWritable;
        ReadOnlySpan<float> homeNetKw = _state.HomeNetKw;
        ReadOnlySpan<RegionRange> homeRanges = _state.City.TransformerRanges;

        for (int t = transformers.Start; t < transformers.End; t++)
        {
            RegionRange range = homeRanges[t];
            double total = 0.0;

            for (int home = range.Start; home < range.End; home++)
            {
                total += homeNetKw[home];
            }

            transformerNetKw[t] = total;
        }
    }

    /// <summary>
    /// Step 7, second half. <b>Implemented, and deliberately serial</b> - see the comment at the
    /// call site. Circuits are the sum of their transformers and substations the sum of their
    /// circuits, both walked in index order.
    /// </summary>
    private void RollUpCircuitsAndSubstations()
    {
        City city = _state.City;
        double[] circuitNetKw = _state.CircuitNetKwWritable;
        double[] substationNetKw = _state.SubstationNetKwWritable;
        ReadOnlySpan<double> transformerNetKw = _state.TransformerNetKw;

        for (int c = 0; c < circuitNetKw.Length; c++)
        {
            circuitNetKw[c] = 0.0;
        }

        for (int s = 0; s < substationNetKw.Length; s++)
        {
            substationNetKw[s] = 0.0;
        }

        // Transformer index order, not circuit order: this walks transformers once and adds each
        // into its circuit, so the addition order per circuit is the transformer numbering - fixed,
        // and independent of how many regions there were.
        for (int t = 0; t < transformerNetKw.Length; t++)
        {
            circuitNetKw[city.TransformerCircuitIndex[t]] += transformerNetKw[t];
        }

        for (int c = 0; c < circuitNetKw.Length; c++)
        {
            substationNetKw[city.CircuitSubstationIndex[c]] += circuitNetKw[c];
        }
    }

    private static int LowerBound(ReadOnlySpan<int> homeIndices, int start)
    {
        int lower = 0;
        int upper = homeIndices.Length;
        while (lower < upper)
        {
            int middle = lower + ((upper - lower) / 2);
            if (homeIndices[middle] < start)
            {
                lower = middle + 1;
            }
            else
            {
                upper = middle;
            }
        }

        return lower;
    }
}

/// <summary>
/// The fixed step order from <c>PLAN.md</c> 1.2, named so that tests and documentation can refer to
/// positions rather than repeating the list. Record 0039 explains why the order is what it is.
/// </summary>
public enum StepOrder
{
    /// <summary>
    /// Not a step. Present because CA1008 requires a zero value, and because a default-initialised
    /// <see cref="StepOrder"/> field meaning "step 1" would be a trap.
    /// </summary>
    None = 0,

    /// <summary>Sample weather. <c>PLAN.md</c> 1.8.</summary>
    SampleWeather = 1,

    /// <summary>Occupant events. <c>PLAN.md</c> 1.6.</summary>
    OccupantEvents = 2,

    /// <summary>Local controllers choose device power. <c>PLAN.md</c> 1.3, 1.4.</summary>
    LocalControl = 3,

    /// <summary>Apply VPP dispatch overrides. Phase 3.</summary>
    DispatchOverrides = 4,

    /// <summary>Integrate physics. <c>PLAN.md</c> 1.3, 1.4.</summary>
    IntegratePhysics = 5,

    /// <summary>Compute home net load.</summary>
    HomeNetLoad = 6,

    /// <summary>Aggregate to transformer, circuit, substation.</summary>
    Aggregate = 7,

    /// <summary>Grid checks. <c>PLAN.md</c> 1.9.</summary>
    GridChecks = 8,

    /// <summary>Publisher decides what to report. <c>PLAN.md</c> 1.11.</summary>
    Publish = 9,
}
