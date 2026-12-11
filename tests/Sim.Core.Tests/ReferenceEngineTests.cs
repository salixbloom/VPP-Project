using CsCheck;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.2's required tests for the reference engine.
/// <para>
/// Steps 1 to 5 of the step order are stubs owned by 1.3, 1.4, 1.6 and 1.8, so nothing in the engine
/// yet produces a non-zero device power. These tests therefore <b>write device power themselves</b> -
/// supplying the inputs local control will eventually compute - and then assert what 1.2 actually
/// implements: net load, aggregation, determinism and partition invariance. Without that, every
/// conservation property would hold trivially over an all-zero state and prove nothing.
/// </para>
/// </summary>
// Class-level default, with method-level traits where PLAN.md's category table names a more
// specific kind. PLAN 1.2 calls its tests out by category - "Conservation (property)",
// "Determinism", "Metamorphic" - and that table is what CI's filters and the push/nightly split
// are built on, so a determinism test reachable only as Unit cannot be selected as what it is.
//
// MEASURED, because the semantics decide whether this is enough: xUnit UNIONS class- and
// method-level traits rather than overriding. In this project, 51 Unit + 8 Property + 1
// Determinism + 1 Metamorphic = 61 against a total of 57, and the four double counts are exactly
// the four tests tagged below. So each is now selectable by its real category while remaining
// under Unit as well. Harmless for CI's current filters, which only exclude Integration,
// EndToEnd, Validation and Performance - but it does mean "Category=Unit" is not a clean
// selection of unit tests, which is why one class per category is the end state.
//
// The end state is one class per category, which is already the convention elsewhere in this
// project (SimTimeProviderTests and UnitsTests each split a Property class out). 1.3 adds
// Analytical, Property, Metamorphic and Golden tests for the thermal model and is where that
// layout gets established for engine tests; splitting this file first would be churn for no
// behaviour change.
[Trait("Category", "Unit")]
public sealed class ReferenceEngineTests
{
    /// <summary>
    /// Writes a deterministic, sign-varied power into every device, standing in for what 1.3 and
    /// 1.4 will compute. Both signs appear, because decision 0001 makes the sign meaningful and a
    /// same-sign fixture could not catch a dropped negative.
    /// </summary>
    private static void FillDevicePower(SimState state, int offset = 0)
    {
        for (int t = 0; t < state.Devices.Count; t++)
        {
            DeviceState device = state.DevicesWritable[t];
            float[] power = device.PowerKwWritable;

            for (int i = 0; i < power.Length; i++)
            {
                // A spread of values rather than a constant: a constant would make a mis-indexed
                // sum produce the right total by accident.
                int n = i + offset + ((int)device.Kind * 7);
                power[i] = device.Kind == DeviceKind.SolarPv
                    ? -(0.25f + (n % 5) * 0.5f)   // PV only exports
                    : 0.5f + (n % 7) * 0.75f;
            }
        }
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.2: "a home with no devices has net load equal to its base load."
    /// <para>
    /// Every home has a base load - it is a device kind, not a separate field - so "no devices"
    /// means no controllable ones.
    /// </para>
    /// </summary>
    [Fact]
    public void A_home_with_only_a_base_load_has_net_load_equal_to_it()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 3)
            .WithDevice(DeviceKind.BaseLoad, [0, 1, 2])
            .Build();

        SimState state = new(city);
        DeviceState baseLoad = state.DevicesWritable[0];
        baseLoad.PowerKwWritable[0] = 1.25f;
        baseLoad.PowerKwWritable[1] = 2.5f;
        baseLoad.PowerKwWritable[2] = 0.75f;

        new ReferenceEngine(state).Step();

        state.HomeNetKw[0].ShouldBe(1.25f);
        state.HomeNetKw[1].ShouldBe(2.5f);
        state.HomeNetKw[2].ShouldBe(0.75f);
    }

    /// <summary>
    /// A home with a battery and PV nets them against each other, signs included. Without this the
    /// test above would pass for an engine that ignored every table after the first.
    /// </summary>
    [Fact]
    public void A_home_with_several_devices_nets_them_with_signs()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 2)
            .WithDevice(DeviceKind.BaseLoad, [0, 1])
            .WithDevice(DeviceKind.SolarPv, [1])
            .Build();

        SimState state = new(city);
        state.DevicesWritable[0].PowerKwWritable[0] = 3.0f;   // home 0 base load
        state.DevicesWritable[0].PowerKwWritable[1] = 3.0f;   // home 1 base load
        state.DevicesWritable[1].PowerKwWritable[0] = -5.0f;  // home 1 PV, exporting

        new ReferenceEngine(state).Step();

        state.HomeNetKw[0].ShouldBe(3.0f);

        // 3 drawn minus 5 exported: the home is a net exporter, which decision 0001 makes negative.
        state.HomeNetKw[1].ShouldBe(-2.0f);
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.2 conservation: "each home's net load equals the sum of its components
    /// (with signs)."
    /// </summary>
    [Fact]
    [Trait("Category", "Property")]
    public void Each_home_net_load_is_the_sum_of_its_devices()
    {
        CityGenerators.CityWithDevices.Sample(city =>
        {
            SimState state = new(city);
            FillDevicePower(state);

            new ReferenceEngine(state).Step();

            // Recomputed independently, by walking homes rather than tables - the opposite
            // direction from the engine, so a mis-indexed sweep cannot agree with itself.
            for (int home = 0; home < city.HomeCount; home++)
            {
                double expected = 0.0;

                for (int t = 0; t < city.Devices.Count; t++)
                {
                    DeviceTable table = city.Devices[t];
                    ReadOnlySpan<int> homes = table.HomeIndices;
                    ReadOnlySpan<float> power = state.Devices[t].PowerKw;

                    for (int i = 0; i < homes.Length; i++)
                    {
                        if (homes[i] == home)
                        {
                            expected += power[i];
                        }
                    }
                }

                Tolerance.ShouldBeClose(
                    expected, state.HomeNetKw[home], $"home {home} net load", relative: 1e-5);
            }
        });
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.2 conservation: "transformer totals = sum of their homes; circuit totals =
    /// sum of transformers; substation = sum of circuits."
    /// </summary>
    [Fact]
    [Trait("Category", "Property")]
    public void Aggregates_reconcile_at_every_level()
    {
        CityGenerators.CityWithDevices.Sample(city =>
        {
            SimState state = new(city);
            FillDevicePower(state);

            new ReferenceEngine(state).Step();

            AssertAggregatesReconcile(state);
        });
    }

    private static void AssertAggregatesReconcile(SimState state)
    {
        City city = state.City;

        for (int t = 0; t < city.TransformerCount; t++)
        {
            RegionRange range = city.TransformerRanges[t];
            double expected = 0.0;

            for (int home = range.Start; home < range.End; home++)
            {
                expected += state.HomeNetKw[home];
            }

            Tolerance.ShouldBeClose(
                expected, state.TransformerNetKw[t], $"transformer {t}", relative: 1e-9);
        }

        double[] circuits = new double[city.CircuitCount];
        for (int t = 0; t < city.TransformerCount; t++)
        {
            circuits[city.TransformerCircuitIndex[t]] += state.TransformerNetKw[t];
        }

        for (int c = 0; c < city.CircuitCount; c++)
        {
            Tolerance.ShouldBeClose(circuits[c], state.CircuitNetKw[c], $"circuit {c}", relative: 1e-9);
        }

        double[] substations = new double[city.SubstationCount];
        for (int c = 0; c < city.CircuitCount; c++)
        {
            substations[city.CircuitSubstationIndex[c]] += state.CircuitNetKw[c];
        }

        for (int s = 0; s < city.SubstationCount; s++)
        {
            Tolerance.ShouldBeClose(
                substations[s], state.SubstationNetKw[s], $"substation {s}", relative: 1e-9);
        }

        // And the whole city reconciles end to end: the sum of substations must equal the sum of
        // homes. Each level agreeing with the one below does not by itself prove nothing was lost
        // at the top.
        double homeTotal = 0.0;
        for (int home = 0; home < city.HomeCount; home++)
        {
            homeTotal += state.HomeNetKw[home];
        }

        double substationTotal = 0.0;
        for (int s = 0; s < city.SubstationCount; s++)
        {
            substationTotal += state.SubstationNetKw[s];
        }

        Tolerance.ShouldBeCloseTotal(homeTotal, substationTotal, city.HomeCount, "city total");
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.2 determinism: "same seed with 1, 2, 4 and N threads to identical state
    /// hashes at every checkpoint."
    /// <para>
    /// Hashes, not tolerances: this is the one property where a difference of one bit is a failure.
    /// Decision 0008's whole purpose is that results do not depend on thread count, and floating
    /// point makes that a real risk - which is why the cross-region roll-up is serial and in index
    /// order.
    /// </para>
    /// </summary>
    [Fact]
    [Trait("Category", "Determinism")]
    public void Results_are_identical_at_one_two_four_and_many_threads()
    {
        City city = CityForParallelism();

        string reference = RunAndHash(city, threads: 1);

        // WHAT THIS TEST CAN AND CANNOT DO, measured rather than assumed.
        //
        // The real protection against a thread-count-dependent result is structural: regions own
        // disjoint home and transformer ranges, and the cross-region roll-up is serial and in index
        // order. This test is a backstop, and a probabilistic one - comparing outputs only detects a
        // data race on a run where the race actually manifests.
        //
        // Injecting a genuine race (a substation total accumulated in the parallel phase, where
        // several regions share the slot) this assertion caught it on two process runs out of three.
        // Repeating the comparison eight times within one process did NOT improve that: the miss
        // correlates with the process, not the attempt, because whether Parallel.For actually runs
        // regions concurrently depends on thread-pool state at start-up. So there is one pass here;
        // extra passes cost time and measurably caught nothing more.
        //
        // The honest summary: this catches such a bug about two runs in three, which across many
        // pushes is good cumulative cover, and it is not a substitute for the structural argument.
        foreach (int threads in new[] { 2, 4, Environment.ProcessorCount, -1 })
        {
            RunAndHash(city, threads).ShouldBe(
                reference,
                $"state hash at {threads} threads must equal the single-threaded hash");
        }
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.2 metamorphic: "splitting a circuit into two regions doesn't change any
    /// home's trajectory or the combined totals."
    /// </summary>
    [Fact]
    [Trait("Category", "Metamorphic")]
    public void Splitting_circuits_into_more_regions_changes_nothing()
    {
        City city = CityForParallelism();

        string reference = RunAndHash(city, threads: -1, piecesPerCircuit: 1);

        foreach (int pieces in new[] { 2, 3, 5 })
        {
            RunAndHash(city, threads: -1, piecesPerCircuit: pieces).ShouldBe(
                reference,
                $"splitting each circuit into {pieces} regions must not change any result");
        }
    }

    /// <summary>
    /// A city with several circuits and several transformers each, so splitting has something to
    /// split and parallelism has something to parallelise.
    /// </summary>
    private static City CityForParallelism()
    {
        TestCityBuilder builder = new();
        builder.WithSubstations(2);

        for (int circuit = 0; circuit < 6; circuit++)
        {
            for (int transformer = 0; transformer < 5; transformer++)
            {
                // Uneven home counts: equal ones would let an off-by-one in the range arithmetic
                // cancel out.
                builder.WithTransformer(circuit, 3 + ((circuit + transformer) % 4));
            }
        }

        City city0 = builder.Build();

        // Devices, or there is nothing to compute. The first version of this fixture had none, so
        // every net load was zero, every hash was the hash of zeros, and the determinism and
        // metamorphic tests above passed while proving nothing. The sensitivity guard caught it.
        //
        // Rebuilt with the same topology plus a device mix: a base load everywhere, and the other
        // kinds on overlapping subsets so homes differ from each other and some export.
        TestCityBuilder withDevices = new();
        withDevices.WithSubstations(2);

        for (int circuit = 0; circuit < 6; circuit++)
        {
            for (int transformer = 0; transformer < 5; transformer++)
            {
                withDevices.WithTransformer(circuit, 3 + ((circuit + transformer) % 4));
            }
        }

        int homeCount = city0.HomeCount;

        withDevices.WithDevice(DeviceKind.BaseLoad, Enumerable.Range(0, homeCount));
        withDevices.WithDevice(
            DeviceKind.SolarPv,
            Enumerable.Range(0, homeCount).Where(h => h % 3 == 0),
            maxDischargeKw: 6.0f);
        withDevices.WithDevice(
            DeviceKind.Battery,
            Enumerable.Range(0, homeCount).Where(h => h % 4 == 1),
            maxChargeKw: 5.0f,
            maxDischargeKw: 5.0f,
            capacityKwh: 13.5);
        withDevices.WithDevice(
            DeviceKind.HeatPump,
            Enumerable.Range(0, homeCount).Where(h => h % 5 == 2),
            maxChargeKw: 4.0f);

        return withDevices.Build();
    }

    /// <summary>
    /// Runs a fixed number of steps and hashes the whole state at every checkpoint, so a divergence
    /// is caught at the tick it appears rather than only at the end.
    /// </summary>
    private static string RunAndHash(City city, int threads, int piecesPerCircuit = 1)
    {
        SimState state = new(city);
        FillDevicePower(state);

        RegionPartition partition = piecesPerCircuit == 1
            ? RegionPartition.PerCircuit(city)
            : RegionPartition.SplitCircuits(city, piecesPerCircuit);

        ReferenceEngine engine = new(state, partition, threads);

        List<double> checkpoints = [];

        for (int step = 0; step < 5; step++)
        {
            engine.Step();

            // Every array, every tick. Hashing only the totals would miss a per-home divergence
            // that happened to cancel in the sum.
            for (int home = 0; home < city.HomeCount; home++)
            {
                checkpoints.Add(state.HomeNetKw[home]);
            }

            for (int t = 0; t < city.TransformerCount; t++)
            {
                checkpoints.Add(state.TransformerNetKw[t]);
            }

            for (int c = 0; c < city.CircuitCount; c++)
            {
                checkpoints.Add(state.CircuitNetKw[c]);
            }

            for (int s = 0; s < city.SubstationCount; s++)
            {
                checkpoints.Add(state.SubstationNetKw[s]);
            }

            checkpoints.Add(state.SimTimeSeconds);
        }

        return GoldenFile.HashCheckpoints(checkpoints);
    }

    /// <summary>
    /// The determinism and metamorphic tests compare hashes, so they are only meaningful if the
    /// hash actually responds to the state. If the fixture produced all zeros - or if hashing
    /// silently ignored the arrays - both would pass for an engine that computed nothing. This is
    /// the guard against that.
    /// </summary>
    [Fact]
    public void The_state_hash_responds_to_the_state()
    {
        City city = CityForParallelism();

        string baseline = RunAndHash(city, threads: 1);
        string shifted = RunAndHashWithOffset(city, threads: 1, offset: 1);

        shifted.ShouldNotBe(
            baseline, "a different device power must produce a different state hash");

        // And the state is genuinely non-zero, so the conservation properties above are not
        // holding over an empty city.
        SimState state = new(city);
        FillDevicePower(state);
        new ReferenceEngine(state).Step();

        bool anyNonZero = false;
        for (int home = 0; home < city.HomeCount; home++)
        {
            if (state.HomeNetKw[home] != 0f)
            {
                anyNonZero = true;
                break;
            }
        }

        anyNonZero.ShouldBeTrue("the fixture must produce non-zero loads");

        // Both signs must appear somewhere, or a dropped negative would go unnoticed.
        bool anyNegative = false;
        for (int t = 0; t < state.Devices.Count; t++)
        {
            ReadOnlySpan<float> power = state.Devices[t].PowerKw;
            for (int i = 0; i < power.Length; i++)
            {
                if (power[i] < 0f)
                {
                    anyNegative = true;
                    break;
                }
            }
        }

        anyNegative.ShouldBeTrue("the fixture must include exporting devices");
    }

    private static string RunAndHashWithOffset(City city, int threads, int offset)
    {
        SimState state = new(city);
        FillDevicePower(state, offset);

        ReferenceEngine engine = new(state, RegionPartition.PerCircuit(city), threads);

        List<double> checkpoints = [];
        for (int step = 0; step < 5; step++)
        {
            engine.Step();
            for (int home = 0; home < city.HomeCount; home++)
            {
                checkpoints.Add(state.HomeNetKw[home]);
            }
        }

        return GoldenFile.HashCheckpoints(checkpoints);
    }

    [Fact]
    public void Sim_time_advances_by_the_step_length()
    {
        City city = TestCityBuilder.ThreeHomesOneBattery();
        SimState state = new(city);
        ReferenceEngine engine = new(state);

        state.SimTimeSeconds.ShouldBe(0);

        engine.Step();
        state.SimTimeSeconds.ShouldBe(1, "decision 0004 fixes the reference step at 1 s");

        engine.Run(stepCount: 10);
        state.SimTimeSeconds.ShouldBe(11);
    }

    [Fact]
    public void A_non_positive_step_is_rejected()
    {
        SimState state = new(TestCityBuilder.ThreeHomesOneBattery());
        ReferenceEngine engine = new(state);

        Should.Throw<ArgumentOutOfRangeException>(() => engine.Step(0));
        Should.Throw<ArgumentOutOfRangeException>(() => engine.Step(-1));
        Should.Throw<ArgumentOutOfRangeException>(() => engine.Run(0));
    }

    /// <summary>
    /// Net load is recomputed, not accumulated: running twice without changing device power must
    /// give the same answer, not double it. The zeroing in step 6 is what makes that true.
    /// </summary>
    [Fact]
    public void Stepping_twice_does_not_accumulate_net_load()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 2)
            .WithDevice(DeviceKind.BaseLoad, [0, 1])
            .Build();

        SimState state = new(city);
        state.DevicesWritable[0].PowerKwWritable[0] = 2.0f;
        state.DevicesWritable[0].PowerKwWritable[1] = 4.0f;

        ReferenceEngine engine = new(state);

        engine.Step();
        float afterOne = state.HomeNetKw[0];
        double transformerAfterOne = state.TransformerNetKw[0];

        engine.Step();

        state.HomeNetKw[0].ShouldBe(afterOne);
        state.TransformerNetKw[0].ShouldBe(transformerAfterOne);
        state.CircuitNetKw[0].ShouldBe(6.0);
    }
}
