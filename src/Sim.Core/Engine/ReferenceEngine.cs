using Sim.Core.Cities;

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
/// physics and local control 1.3-1.4, dispatch 3.x, grid checks 1.9, publishing 1.11. Writing
/// placeholder physics here would invent behaviour those sections are supposed to derive, and it
/// would be indistinguishable from the real thing once written. What 1.2 does implement in full is
/// the part it owns: the frame, the parallel decomposition, and aggregation.
/// </para>
/// </summary>
public sealed class ReferenceEngine
{
    private readonly SimState _state;
    private readonly RegionPartition _partition;
    private readonly ParallelOptions _parallelOptions;
    private readonly Action<int> _stepRegion;

    /// <summary>Creates an engine over a state and a partition.</summary>
    /// <param name="state">The state to advance.</param>
    /// <param name="partition">
    /// How to divide the work. Defaults to one region per circuit (decision 0006).
    /// </param>
    /// <param name="maxDegreeOfParallelism">
    /// Thread cap. <c>PLAN.md</c> 1.2 requires identical results at 1, 2, 4 and N threads, so this
    /// exists to make that testable rather than to tune anything.
    /// </param>
    public ReferenceEngine(
        SimState state, RegionPartition? partition = null, int maxDegreeOfParallelism = -1)
    {
        ArgumentNullException.ThrowIfNull(state);

        _state = state;
        _partition = partition ?? RegionPartition.PerCircuit(state.City);
        _partition.Validate(state.City);

        _parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
        };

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
        RunGridChecks();

        // Step 9.
        DecideWhatToReport();

        _state.SimTimeSeconds += stepSeconds;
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
    /// Step 3. <b>Stub:</b> <c>PLAN.md</c> 1.3 and 1.4 own thermal behaviour and device control.
    /// Device power therefore stays at whatever it was set to - zero after construction, or
    /// whatever a test wrote - which is what makes 1.2's conservation properties checkable without
    /// a device model.
    /// </summary>
    private static void ChooseLocalDevicePower(RegionRange homes) => _ = homes;

    /// <summary>
    /// Step 4. <b>Stub:</b> VPP dispatch arrives in Phase 3. Its position matters even while empty:
    /// it comes after local control so an override wins, and before physics so the override is what
    /// gets integrated.
    /// </summary>
    private static void ApplyDispatchOverrides(RegionRange homes) => _ = homes;

    /// <summary>
    /// Step 5. <b>Stub:</b> <c>PLAN.md</c> 1.3 and 1.4 own integration. Nothing here yet changes
    /// state of charge or temperature.
    /// </summary>
    private static void IntegratePhysics(RegionRange homes) => _ = homes;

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

    /// <summary>
    /// Step 8. <b>Stub:</b> <c>PLAN.md</c> 1.9 owns the grid layer and its limits, and
    /// <c>Sim.Grid</c> is empty.
    /// </summary>
    private static void RunGridChecks()
    {
    }

    /// <summary>
    /// Step 9. <b>Stub:</b> <c>PLAN.md</c> 1.11 owns the publisher and decision 0009 its
    /// report-by-exception rule.
    /// </summary>
    private static void DecideWhatToReport()
    {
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
