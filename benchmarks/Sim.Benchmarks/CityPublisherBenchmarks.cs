using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using Contracts;
using Contracts.V1;
using MQTTnet;
using Sim.Host;

namespace Sim.Benchmarks;

/// <summary>Serializes typical and large circuit batches through the host's MQTT publication path.</summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 8)]
public class CityPublisherBenchmarks
{
    private Publication _publication;
    private static readonly Func<MqttApplicationMessage, CancellationToken, Task> Acknowledge =
        static (_, _) => Task.CompletedTask;

    [Params(100, 1000)]
    public int Readings { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        TelemetryBatch batch = new() { CircuitId = 1, Sequence = 300, SimTimeSeconds = 300 };
        for (uint id = 1; id <= Readings; id++)
        {
            batch.Readings.Add(new DeviceReading
            {
                DeviceId = id,
                SimTimeSeconds = 300,
                PowerKw = (id % 8) - 3f,
                StateOfChargeFraction = 0.5f,
                TemperatureC = 20f,
                UnderDispatch = id % 3 == 0,
            });
        }

        _publication = new Publication(Topics.Telemetry(1), batch);
    }

    [Benchmark]
    public Task PublishCircuitBatch() => CityRun.SendAsync(_publication, Acknowledge, null, CancellationToken.None);
}
