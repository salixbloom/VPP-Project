using System.Buffers;
using System.Collections.Concurrent;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Shouldly;
using Sim.Host;
using Vpp.Ingest;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// An unpaced run against a VPP that stops reading for a while, through a real broker with its
/// default queue. The broker drops what does not fit, so every batch arrives only if the simulator
/// waits (decision 0083).
/// </summary>
[Trait("Category", "Integration")]
public sealed class VppBacklogIntegrationTests(MosquittoContainer broker) : IClassFixture<MosquittoContainer>, IDisposable
{
    // Ten circuits at one batch a second: 1,000 queued messages is 100 seconds of the run.
    private const int Circuits = 10;
    private const long PastTheQueue = 300;
    private const long CheckedSeconds = 500;

    private readonly string _directory = Directory.CreateTempSubdirectory("backlog-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task A_VPP_that_falls_behind_an_unpaced_run_misses_nothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string scenario = Path.Combine(_directory, "city.json");
        await File.WriteAllTextAsync(scenario, """
            {"startUtc":"2024-07-15T18:00:00Z","durationSeconds":3600,"seed":5,"speed":0,
             "syntheticCity":{"homeCount":40,"circuitCount":10,"transformersPerCircuit":1,"homesPerTransformer":4}}
            """, ct);
        IConfiguration config = broker.Configuration(new KeyValuePair<string, string?>("SIM_SCENARIO_PATH", scenario));

        SimControlState control = new();
        using IngestProgressTracker progress = new();
        ConcurrentQueue<(uint Circuit, ulong Sequence)> received = new();
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool slowed = false;
        using IMqttClient vpp = new MqttClientFactory().CreateMqttClient();
        vpp.ApplicationMessageReceivedAsync += async args =>
        {
            ReadOnlySequence<byte> payload = args.ApplicationMessage.Payload;
            TelemetryBatch batch = MessageSerializer.Parse(TelemetryBatch.Parser, BuffersExtensions.ToArray(in payload));

            // Stop reading after the first second, until the run is held or has overrun the queue.
            while (batch.SimTimeSeconds > 1 && !slowed)
            {
                slowed = control.WaitingForVpp || control.Weather.SimTimeSeconds > PastTheQueue;
                await Task.Delay(5, ct).ConfigureAwait(false);
            }

            received.Enqueue((batch.CircuitId, batch.Sequence));
            progress.TelemetryProcessed(batch.SimTimeSeconds);
            if (batch.SimTimeSeconds > CheckedSeconds)
            {
                done.TrySetResult();
            }
        };
        await vpp.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(broker.Host, broker.Port)
            .WithClientId("backlog-vpp").WithCleanSession().WithProtocolVersion(MqttProtocolVersion.V500).Build(), ct);
        await vpp.SubscribeAsync("sim/+/telemetry", MqttQualityOfServiceLevel.AtLeastOnce, ct);

        PublishLag lag = new(TimeProvider.System);
        using SimulationMetrics metrics = new(lag);
        using ProgressReporter reporter = new(NullLogger<ProgressReporter>.Instance, config, progress);
        using TelemetryPublisher publisher = new(NullLogger<TelemetryPublisher>.Instance, config, new PublishLog(),
            lag, metrics, new RecordingLifetime(), control);
        try
        {
            await reporter.StartAsync(ct);
            await publisher.StartAsync(ct);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            await reporter.StopAsync(CancellationToken.None);
        }

        for (uint circuit = 1; circuit <= Circuits; circuit++)
        {
            received.Where(batch => batch.Circuit == circuit && batch.Sequence <= CheckedSeconds)
                .Select(batch => (long)batch.Sequence).Distinct().Order()
                .ShouldBe(Enumerable.Range(1, (int)CheckedSeconds).Select(second => (long)second), $"circuit {circuit}");
        }
    }
}
