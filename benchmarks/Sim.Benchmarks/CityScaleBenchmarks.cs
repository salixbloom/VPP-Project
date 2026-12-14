using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Core.Engine;

namespace Sim.Benchmarks;

/// <summary>Compares the two serial engines under the same scheduled inputs at each city size.</summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 2, iterationCount: 5)]
public class CityScaleBenchmarks
{
    internal const int WindowSeconds = 20;
    private const int FirstMeasuredSecond = 1;
    private const int LocalStart = (16 * 3600) + (59 * 60) + 50;
    private static readonly IEventWeatherSource Weather = new WindowWeather();
    private static readonly GridBroadcasts Broadcasts = new(
        [new(3, -1.25f, 0), new(8, null, 0.004f), new(15, 0.75f, -0.003f)], frequencyGainKw: 90f);

    private City _city = null!;
    private RegionPartition _partition = null!;
    private SimState _state = null!;
    private ReferenceEngine _reference = null!;
    private EventDrivenEngine _events = null!;

    [Params(10_000, 100_000, 1_000_000)]
    public int Homes { get; set; }

    [GlobalSetup]
    public void BuildCity()
    {
        int circuits = Homes / 500;
        _city = CityGenerator.Generate(new CityParameters(Homes, SubstationCount: Homes / 10_000,
            circuits, TransformersPerCircuit: 25, HomesPerTransformer: 20, AdoptionRates.Default, Seed: 1));
        _partition = RegionPartition.PerCircuit(_city);
    }

    // Reset each method to the same simulated time and battery state outside the measured
    // window. The first completed step initializes the controller caches before timing starts.
    [IterationSetup(Target = nameof(ReferenceWindow))]
    public void ResetReference()
    {
        _state = CreateState();
        _reference = new ReferenceEngine(_state, _partition, maxDegreeOfParallelism: 1,
            utcOffsetSeconds: LocalStart, weather: Weather, broadcasts: Broadcasts);
        _reference.Step();
    }

    [IterationSetup(Target = nameof(EventDrivenWindow))]
    public void ResetEvents()
    {
        _state = CreateState();
        _events = new EventDrivenEngine(_state, _partition, maxDegreeOfParallelism: 1,
            utcOffsetSeconds: LocalStart, weather: Weather, broadcasts: Broadcasts);
        _events.AdvanceTo(FirstMeasuredSecond);
    }

    [Benchmark(Baseline = true)]
    public long ReferenceWindow()
    {
        _reference.Run(WindowSeconds);
        return _state.SimTimeSeconds;
    }

    [Benchmark]
    public long EventDrivenWindow()
    {
        _events.AdvanceTo(FirstMeasuredSecond + WindowSeconds);
        return _state.SimTimeSeconds;
    }

    private SimState CreateState()
    {
        SimState state = new(_city);
        DeviceState batteries = state.Devices.Single(device => device.Kind == DeviceKind.Battery);
        batteries.StateOfChargeFractionWritable.AsSpan().Fill(0.5f);
        return state;
    }

    private sealed class WindowWeather : IEventWeatherSource
    {
        private const int ChangeSecond = 12;

        public WeatherSample Sample(long simTimeSeconds) =>
            simTimeSeconds < ChangeSecond ? new(-12, 350) : new(-9, 250);

        public long NextChangeAfter(long simTimeSeconds) =>
            simTimeSeconds < ChangeSecond ? ChangeSecond : long.MaxValue;
    }
}
