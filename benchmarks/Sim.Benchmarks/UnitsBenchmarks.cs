using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using Sim.Core;

namespace Sim.Benchmarks;

/// <summary>
/// The placeholder benchmark <c>PLAN.md</c> 0.7 asks for, wired into CI with a stored baseline.
/// <para>
/// It measures <see cref="Units"/> because that is the only real computation in the solution today
/// and because every step kernel in Phase 1 will call these conversions in its inner loop
/// (<c>PLAN.md</c> 1.2's step order ends in energy integration and aggregation). So this is a
/// placeholder in scope but not in kind: the harness, the baseline file and the CI wiring are the
/// things being established, and 1.15 extends them to the real suites rather than replacing them.
/// </para>
/// <para>
/// <b>ShortRunJob is deliberately not used.</b> Record 0002 records what happened when it was: at 3
/// iterations the wrapper-vs-float comparison produced a 1.14x "penalty" that disappeared at 15
/// iterations, so a ShortRunJob result must never back a decision. This uses an explicit, slightly
/// reduced job - enough iterations to be meaningful, few enough to finish inside a CI step.
/// </para>
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 10)]
public class UnitsBenchmarks
{
    /// <summary>
    /// Sized to exceed L1 but stay well inside L2, so the loop measures arithmetic rather than
    /// cache misses. A hot path at Spokane scale will be memory-bound, and 1.15 is where that gets
    /// measured on purpose; mixing the two here would make the baseline hard to interpret.
    /// </summary>
    private const int SampleCount = 4096;

    private const double StepSeconds = 1.0;

    private double[] _powerKw = [];

    [GlobalSetup]
    public void Setup()
    {
        // Fixed seed: a benchmark whose inputs change between runs cannot be compared to a stored
        // baseline, and the determinism rule in AGENTS.md applies here too.
        var random = new Random(20261209);

        _powerKw = new double[SampleCount];
        for (int i = 0; i < SampleCount; i++)
        {
            // Spans both signs, per decision 0001: positive draws, negative exports. A benchmark
            // over one sign only would miss a branch in the import/export split below.
            _powerKw[i] = (random.NextDouble() * 20.0) - 10.0;
        }
    }

    /// <summary>Energy integration, the conversion every step performs per device.</summary>
    [Benchmark(Baseline = true)]
    public double EnergyFromPower()
    {
        double total = 0.0;
        for (int i = 0; i < _powerKw.Length; i++)
        {
            total += Units.EnergyKwhFromPowerKw(_powerKw[i], StepSeconds);
        }

        return total;
    }

    /// <summary>
    /// The import/export split, branch-heavy by construction: decision 0001 keeps power signed
    /// while settlement needs two non-negative magnitudes.
    /// <para>
    /// Measured result, which contradicts the obvious guess: this is the <b>fastest</b> of the
    /// three at 0.81x the baseline. Two comparisons beat a divide, and the branches are perfectly
    /// predictable over a fixed input array. So the branchless rewrite that suggests itself here
    /// would optimise the cheapest operation in the set - see benchmarks/baselines/README.md before
    /// proposing it. Caveat: predictable input makes this a lower bound on the branch cost, not a
    /// general claim about alternating load.
    /// </para>
    /// </summary>
    [Benchmark]
    public double SplitImportExport()
    {
        double total = 0.0;
        for (int i = 0; i < _powerKw.Length; i++)
        {
            total += Units.ToGridImportKw(_powerKw[i]) - Units.ToGridExportKw(_powerKw[i]);
        }

        return total;
    }

    /// <summary>Round trip: power to energy and back, which 1.11's meter path performs.</summary>
    [Benchmark]
    public double PowerEnergyRoundTrip()
    {
        double total = 0.0;
        for (int i = 0; i < _powerKw.Length; i++)
        {
            double energyKwh = Units.EnergyKwhFromPowerKw(_powerKw[i], StepSeconds);
            total += Units.AveragePowerKwFromEnergyKwh(energyKwh, StepSeconds);
        }

        return total;
    }
}
