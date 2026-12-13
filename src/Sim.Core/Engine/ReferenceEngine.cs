using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Devices;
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
/// <para>
/// <b>Most steps are stubs at 1.2, and deliberately so.</b> Weather is 1.8, occupants 1.6, device
/// physics and local control 1.3-1.4, command execution 1.10, grid checks 1.9, and publishing 1.11.
/// The reference engine owns the frame, the parallel decomposition and aggregation.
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

    private readonly SimState _state;
    private readonly DeviceCommunications? _communications;
    private readonly IGridObserver? _gridObserver;
    private readonly RegionPartition _partition;
    private readonly ParallelOptions _parallelOptions;
    private readonly Action<int> _stepRegion;
    private readonly ulong _seed;
    private readonly int _utcOffsetSeconds;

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
    public ReferenceEngine(
        SimState state,
        RegionPartition? partition = null,
        int maxDegreeOfParallelism = -1,
        ulong seed = 1,
        int utcOffsetSeconds = -8 * 3600,
        DeviceCommunications? communications = null,
        IGridObserver? gridObserver = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (communications is not null && !ReferenceEquals(communications.State, state))
        {
            throw new ArgumentException("Communications must belong to this simulation state.", nameof(communications));
        }

        _communications = communications;
        _gridObserver = gridObserver;
        _seed = seed;
        _utcOffsetSeconds = utcOffsetSeconds;
        _state = state;
        _partition = partition ?? RegionPartition.PerCircuit(state.City);
        _partition.Validate(state.City);

        _parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
        };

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
                    DeviceKind.SolarPv => DeviceSpecs.SolarPv(table, i),
                    DeviceKind.WaterHeater => DeviceSpecs.WaterHeater(table, i),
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

        // Published to the region kernel before any worker starts, so the parallel phase has a
        // happens-before edge on this write and every region integrates over the same duration.
        _stepSeconds = stepSeconds;
        long endSeconds = checked(_state.SimTimeSeconds + stepSeconds);
        _communications?.BeforeStep(_state.SimTimeSeconds, _deviceSpecs);

        // Steps 1-6 per region, in parallel. Each region writes only its own home range and its own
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
        RollUpCircuitsAndSubstations();

        // Step 8.
        _gridObserver?.Observe(endSeconds, stepSeconds, _state.TransformerNetKw,
            _state.CircuitNetKw, _state.SubstationNetKw);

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
    /// Steps one region through the per-home part of the order: steps 1 to 6, plus the
    /// per-transformer half of step 7.
    /// </summary>
    private void StepRegion(int region)
    {
        RegionRange homes = _partition.HomeRanges[region];
        RegionRange transformers = _partition.TransformerRanges[region];

        SampleWeather(homes);
        RaiseOccupantEvents(homes);
        ChooseLocalDevicePower(homes);
        ApplyDispatchOverrides(homes);
        IntegratePhysics(homes);
        ComputeHomeNetLoad(homes);
        AggregateTransformers(transformers);
    }

    /// <summary>
    /// Step 1. <b>Stub:</b> <c>PLAN.md</c> 1.8 owns the weather model and <c>Sim.Weather</c> is
    /// empty. Sampling invented weather here would produce trajectories that look like physics.
    /// </summary>
    private static void SampleWeather(RegionRange homes) => _ = homes;

    /// <summary>
    /// Step 2. <b>Stub:</b> <c>PLAN.md</c> 1.6 owns occupants.
    /// </summary>
    private static void RaiseOccupantEvents(RegionRange homes) => _ = homes;

    /// <summary>
    /// Step 3. <b>Implemented</b> for base load, HVAC, solar PV, the water heater and the battery.
    /// Each device's local controller chooses its power for this step, using only what is known at
    /// the start of the step (decision 0039).
    /// <para>
    /// <b>The battery runs last, in a second pass.</b> Self-consumption is defined against the
    /// home's net load <i>excluding</i> the battery, so it cannot be decided until every other
    /// device has chosen. Running it in the same pass would make the answer depend on the order
    /// device tables happen to appear in the city file, which is exactly the kind of hidden
    /// ordering dependence decision 0008 and 0039 exist to eliminate.
    /// </para>
    /// <para>
    /// <b>The EV charger is still inert.</b> It needs an arrival/departure session, and
    /// <c>PLAN.md</c> 1.6 owns occupant behaviour. Giving it an invented commute here would be the
    /// mistake 0036 avoided twice; its power stays at zero and the gap is stated rather than
    /// papered over.
    /// </para>
    /// </summary>
    private void ChooseLocalDevicePower(RegionRange homes)
    {
        IReadOnlyList<DeviceTable> tables = _state.City.Devices;
        DeviceState[] states = _state.DevicesWritable;

        ReadOnlySpan<HomeArchetype> archetypes = HomeArchetype.All;
        ReadOnlySpan<int> archetypeIndex = _state.City.HomeArchetypeIndex;
        ReadOnlySpan<uint> homeIds = _state.City.HomeIds;
        ReadOnlySpan<float> indoorC = _state.HomeIndoorC;
        ReadOnlySpan<HvacMode> modes = _state.HomeHvacMode;

        long simTime = _state.SimTimeSeconds;
        float outdoorC = _state.OutdoorC;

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

            for (int i = 0; i < homeIndices.Length; i++)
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
                    DeviceKind.BaseLoad => BaseLoadPowerKw(archetype, homeIds[home], simTime),
                    DeviceKind.HeatPump => HvacPowerKw(archetype, indoorC[home], modes[home], outdoorC, simTime),
                    DeviceKind.SolarPv => SolarPv.Output(
                        (SolarPvSpec)_deviceSpecs[t][i]!, _state.IrradianceWPerM2).PowerKw,
                    DeviceKind.WaterHeater => WaterHeaterPowerKw(
                        (WaterHeaterSpec)_deviceSpecs[t][i]!, states[t], i),

                    // EvCharger: inert until 1.6 supplies sessions. Unspecified: not a real device.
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
    /// <returns>Base load, kW.</returns>
    private float BaseLoadPowerKw(HomeArchetype archetype, uint homeId, long simTime)
    {
        int secondOfDay = ThermostatSchedule.LocalSecondOfDay(simTime, _utcOffsetSeconds);

        float noise = SimRandom.UnitNoise(
            _seed, homeId, DrawPurpose.BaseLoadNoise, simTime, drawIndex: 0);

        return BaseLoad.PowerKw(
            BaseLoadProfile.TypicalResidential,
            archetype.BaseLoadDailyKwh,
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
    /// <param name="indoorC">Indoor temperature at the start of the step.</param>
    /// <param name="mode">Thermostat mode carried from the previous step.</param>
    /// <param name="outdoorC">Outdoor temperature.</param>
    /// <param name="simTime">Sim time at the start of the step.</param>
    /// <returns>Electrical draw, kW.</returns>
    private float HvacPowerKw(
        HomeArchetype archetype, float indoorC, HvacMode mode, float outdoorC, long simTime)
    {
        HomeThermalResult result = HomeThermalStep.Step(
            archetype,
            indoorC,
            mode,
            outdoorC,
            internalGainKw: 0f,
            simTime,
            _utcOffsetSeconds,
            _stepSeconds);

        return result.Hvac.ElectricalKw;
    }

    /// <summary>
    /// A water heater's draw this step, from its tank temperature.
    /// </summary>
    /// <param name="spec">The heater's precomputed parameters.</param>
    /// <param name="state">That table's per-tick state.</param>
    /// <param name="index">Row within the table.</param>
    /// <returns>Electrical draw, kW.</returns>
    private float WaterHeaterPowerKw(WaterHeaterSpec spec, DeviceState state, int index)
    {

        // Tank temperature lives in the device state's TemperatureC column. A tank initialised to
        // zero would read as freezing and fire the element for hours, so an unset tank is treated
        // as being at setpoint - the same reasoning as SimState seeding indoor temperature.
        float tankC = state.TemperatureC[index];
        if (tankC <= 0f)
        {
            tankC = spec.SetpointC;
        }

        // Draws come from 1.6; until then the tank only loses heat to standby, which is still a
        // real load and still cycles the element.
        WaterHeaterResult result = WaterHeater.Step(
            spec,
            tankC,
            state.HeatingWritable[index],
            ambientC: AmbientIndoorC,
            drawKwh: 0.0,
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

            for (int i = 0; i < homeIndices.Length; i++)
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

        for (int i = 0; i < batteryHomes.Length; i++)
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

            BatteryResult result = Devices.Battery.Step(
                spec,
                storedKwh,
                BatteryMode.SelfConsumption,
                netBeforeBattery[home - homes.Start],
                dispatchKw: 0f,
                _stepSeconds);

            batteryPower[i] = result.PowerKw;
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
            for (int row = 0; row < batteryHomes.Length; row++)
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
    /// Step 5. <b>Implemented</b> for indoor temperature, battery state of charge and tank
    /// temperature. Turns the power chosen in step 3 into state change over the step.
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

            HomeThermalResult result = HomeThermalStep.Step(
                archetype,
                indoorC[home],
                modes[home],
                outdoorC,
                internalGainKw: 0f,
                simTime,
                _utcOffsetSeconds,
                _stepSeconds);

            indoorC[home] = result.IndoorC;
            modes[home] = result.Mode;
        }
    }

    /// <summary>Advances battery state of charge and water-heater tank temperature.</summary>
    /// <param name="homes">The region's home range.</param>
    private void IntegrateDeviceState(RegionRange homes)
    {
        IReadOnlyList<DeviceTable> tables = _state.City.Devices;
        DeviceState[] states = _state.DevicesWritable;

        for (int t = 0; t < tables.Count; t++)
        {
            DeviceTable table = tables[t];

            if (table.Kind is not (DeviceKind.Battery or DeviceKind.WaterHeater))
            {
                continue;
            }

            ReadOnlySpan<int> homeIndices = table.HomeIndices;
            DeviceState state = states[t];

            for (int i = 0; i < homeIndices.Length; i++)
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
                else
                {
                    IntegrateWaterHeater((WaterHeaterSpec)_deviceSpecs[t][i]!, state, i);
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
    private void IntegrateWaterHeater(WaterHeaterSpec spec, DeviceState state, int index)
    {
        float tankC = state.TemperatureC[index];
        if (tankC <= 0f)
        {
            tankC = spec.SetpointC;
        }

        WaterHeaterResult result = WaterHeater.Step(
            spec,
            tankC,
            state.HeatingWritable[index],
            ambientC: AmbientIndoorC,
            drawKwh: 0.0,
            _stepSeconds);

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

            // Home indices ascend (asserted by 1.1's property tests), so this region's devices are
            // a contiguous slice. Found by scanning from the start: a binary search would be faster
            // but this engine is the one that has to be obviously right, and 1.14's event-driven
            // engine is where speed is earned.
            for (int i = 0; i < homeIndices.Length; i++)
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
    private void AggregateTransformers(RegionRange transformers)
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
