using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using Sim.Core.Cities;
using Sim.Core.Engine;

namespace Sim.Benchmarks;

/// <summary>
/// The step kernel benchmark <c>PLAN.md</c> 1.2 requires: "step kernel with
/// <c>MemoryDiagnoser</c> shows zero allocations".
/// <para>
/// Both paths are measured because they are different code. <see cref="ReferenceEngine"/> bypasses
/// <c>Parallel.For</c> when there is one region or one thread, so the serial figure is the kernel
/// proper. Whether <c>Parallel.For</c> allocates per call is the open question this exists to
/// answer rather than assume - and if it does, that allocation belongs to the orchestration, not to
/// the kernel, which is a distinction worth measuring before claiming either way.
/// </para>
/// <para>
/// The city is built here through <see cref="City"/>'s public constructor rather than through
/// <c>Sim.CityBuilder</c> or <c>Tests.Shared</c>: a benchmark must not depend on random generation
/// or on a test-helper project, and a fixed topology keeps runs comparable.
/// </para>
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 10)]
public class StepKernelBenchmarks
{
    private const int Circuits = 8;
    private const int TransformersPerCircuit = 5;

    private SimState _serialState = null!;
    private SimState _parallelState = null!;
    private ReferenceEngine _serial = null!;
    private ReferenceEngine _parallel = null!;

    [GlobalSetup]
    public void Setup()
    {
        City city = BuildCity();

        _serialState = new SimState(city);
        SeedDevicePower(_serialState);

        // One region and one thread: takes the plain loop, no Parallel.For.
        _serial = new ReferenceEngine(
            _serialState, RegionPartition.SplitCircuits(city, 1), maxDegreeOfParallelism: 1);

        _parallelState = new SimState(city);
        SeedDevicePower(_parallelState);

        // One region per circuit, unrestricted threads: takes the Parallel.For path.
        _parallel = new ReferenceEngine(_parallelState, RegionPartition.PerCircuit(city));
    }

    /// <summary>The kernel without parallel orchestration. This figure must be zero allocations.</summary>
    [Benchmark(Baseline = true)]
    public long SerialStep()
    {
        _serial.Step();
        return _serialState.SimTimeSeconds;
    }

    /// <summary>The same work through <c>Parallel.For</c>.</summary>
    [Benchmark]
    public long ParallelStep()
    {
        _parallel.Step();
        return _parallelState.SimTimeSeconds;
    }

    /// <summary>
    /// Builds a fixed city: 8 circuits, 5 transformers each, uneven home counts so that an
    /// off-by-one in the range arithmetic cannot cancel out.
    /// </summary>
    private static City BuildCity()
    {
        int[] homesPer = [12, 9, 15, 11, 13];

        int transformerCount = Circuits * TransformersPerCircuit;
        int homeCount = 0;
        for (int c = 0; c < Circuits; c++)
        {
            for (int t = 0; t < TransformersPerCircuit; t++)
            {
                homeCount += homesPer[t];
            }
        }

        uint[] homeIds = new uint[homeCount];
        int[] homeTransformer = new int[homeCount];
        int[] homeCircuit = new int[homeCount];
        int[] transformerCircuit = new int[transformerCount];
        int[] circuitSubstation = new int[Circuits];
        RegionRange[] circuitRanges = new RegionRange[Circuits];
        RegionRange[] transformerRanges = new RegionRange[transformerCount];

        const int SubstationCount = 2;

        int home = 0;
        for (int c = 0; c < Circuits; c++)
        {
            int circuitStart = home;
            circuitSubstation[c] = c * SubstationCount / Circuits;

            for (int t = 0; t < TransformersPerCircuit; t++)
            {
                int index = (c * TransformersPerCircuit) + t;
                transformerCircuit[index] = c;
                transformerRanges[index] = new RegionRange(home, homesPer[t]);

                for (int i = 0; i < homesPer[t]; i++)
                {
                    homeIds[home] = (uint)(home + 1);
                    homeTransformer[home] = index;
                    homeCircuit[home] = c;
                    home++;
                }
            }

            circuitRanges[c] = new RegionRange(circuitStart, home - circuitStart);
        }

        // A base load everywhere plus PV on every third home, so both signs are present and the
        // multi-table sweep in step 6 is exercised.
        DeviceTable baseLoad = Table(DeviceKind.BaseLoad, homeCount, stride: 1, firstId: 1);
        DeviceTable solar = Table(
            DeviceKind.SolarPv, homeCount, stride: 3, firstId: (uint)homeCount + 1);

        return new City(
            homeIds,
            homeTransformer,
            homeCircuit,
            transformerCircuit,
            circuitSubstation,
            circuitRanges,
            transformerRanges,
            [baseLoad, solar],
            SubstationCount);
    }

    private static DeviceTable Table(DeviceKind kind, int homeCount, int stride, uint firstId)
    {
        int count = 0;
        for (int h = 0; h < homeCount; h += stride)
        {
            count++;
        }

        uint[] ids = new uint[count];
        int[] homes = new int[count];
        float[] charge = new float[count];
        float[] discharge = new float[count];
        double[] capacity = new double[count];
        bool[] enrolled = new bool[count];

        int i = 0;
        for (int h = 0; h < homeCount; h += stride)
        {
            ids[i] = firstId + (uint)i;
            homes[i] = h;
            charge[i] = kind == DeviceKind.SolarPv ? 0f : 4f;
            discharge[i] = kind == DeviceKind.SolarPv ? 6f : 0f;
            capacity[i] = 0.0;
            enrolled[i] = true;
            i++;
        }

        return new DeviceTable(kind, ids, homes, charge, discharge, capacity, enrolled);
    }

    /// <summary>
    /// Fills device power, standing in for what local control will compute once <c>PLAN.md</c> 1.3
    /// and 1.4 land. Without it every value is zero, the step still runs the same instructions, but
    /// a reader could not tell whether the measurement meant anything.
    /// </summary>
    private static void SeedDevicePower(SimState state)
    {
        for (int t = 0; t < state.Devices.Count; t++)
        {
            DeviceState device = state.Devices[t];
            float[] power = device.PowerKwWritable;

            for (int i = 0; i < power.Length; i++)
            {
                power[i] = device.Kind == DeviceKind.SolarPv
                    ? -(0.25f + ((i % 5) * 0.5f))
                    : 0.5f + ((i % 7) * 0.75f);
            }
        }
    }
}
