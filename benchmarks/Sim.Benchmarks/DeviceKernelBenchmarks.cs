using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using Sim.Core.Devices;
using Sim.Core.Occupants;
using Sim.Core.Thermal;

namespace Sim.Benchmarks;

/// <summary>Measures each physical and household step without the city loop or publisher.</summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 2, iterationCount: 5)]
public class DeviceKernelBenchmarks
{
    private const int Evening = 18 * 3600;
    private static readonly EvSession Session = new(Evening - 1800, Evening + 7200, 12);

    [Benchmark]
    public bool OccupancyStep() => Occupancy.IsHome(1, 101, OccupancyProfile.All[0], Evening, 0);

    [Benchmark]
    public HomeThermalResult ThermalStep() =>
        HomeThermalStep.Step(HomeArchetype.All[0], 18f, HvacMode.Heating, -10f, 0.4f, Evening, 0, 1);

    [Benchmark]
    public float ApplianceStep() => BaseLoad.PowerKw(BaseLoadProfile.TypicalResidential, 14, Evening, 0.35f);

    [Benchmark]
    public SolarPvResult SolarStep() => SolarPv.Output(SolarPvSpec.Typical, 550, smokeFactor: 0.8f);

    [Benchmark]
    public BatteryResult BatteryStep() =>
        Battery.Step(BatterySpec.Typical, 6, BatteryMode.SelfConsumption, 2, 0, 1);

    [Benchmark]
    public EvChargeResult EvStep() => EvCharger.Step(EvChargerSpec.Level2, Session, 12, Evening, 1);

    [Benchmark]
    public WaterHeaterResult WaterHeaterStep() => WaterHeater.Step(WaterHeaterSpec.HeatPump, 48, true, 20, 0.02, 1);
}
