using System.Buffers;
using System.Globalization;
using System.Threading.Channels;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;
using Shouldly;
using Sim.Host;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// <c>PLAN-phase2.md</c> 4's "Integration: injected events take effect in the sim at the right
/// sim time" - exercised against <see cref="TelemetryPublisher"/>'s real stub loop and a real
/// broker, the same <c>Sim.Host</c> surface the Dashboard's Controls view
/// (<c>SimControls.razor</c>) drives through <c>Sim.Host</c>'s <c>/control/*</c> HTTP endpoints
/// (<see cref="SimControlState"/>).
/// <para>
/// Pause and a comms outage are told apart by their effect on <b>content</b> - the sequence and
/// sim-time numbers the next delivered batch carries - never by waiting and asserting silence.
/// <c>AGENTS.md</c> bars wall-clock time as a test's proof mechanism; this is the one Integration
/// test in the solution whose subject genuinely paces itself by a real <c>Task.Delay</c> with no
/// injectable clock (<c>PublishStubAsync</c> was built that way for Phase 0.6's live end-to-end
/// demo, before any control surface existed to pause it), so letting a short, real interval pass
/// while paused/outaged is unavoidable staging - but nothing is asserted about that wait itself.
/// Pausing means the next batch picks up exactly one interval after where it left off (nothing
/// was computed while paused); a comms outage means the sequence counter and sim time keep
/// advancing while nothing reaches the broker, so the first batch delivered afterward arrives
/// already several sequence numbers ahead - decision 0060's closed-loop catch-up, observed at its
/// source rather than through <c>Vpp.Ingest</c>.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class SimControlIntegrationTests : IClassFixture<MosquittoContainer>
{
    private const int IntervalSeconds = 1;

    private readonly MosquittoContainer _broker;

    public SimControlIntegrationTests(MosquittoContainer broker) => _broker = broker;

    private IConfiguration StubConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection([
            new("MQTT_BROKER_HOST", _broker.Host),
            new("MQTT_BROKER_PORT", _broker.Port.ToString(CultureInfo.InvariantCulture)),
            new("PUBLISH_INTERVAL_SECONDS", IntervalSeconds.ToString(CultureInfo.InvariantCulture)),
        ])
        .Build();

    private async Task<IMqttClient> ConnectSubscriberAsync(Channel<TelemetryBatch> batches, CancellationToken ct)
    {
        IMqttClient client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += args =>
        {
            ReadOnlySequence<byte> payload = args.ApplicationMessage.Payload;
            TelemetryBatch batch = MessageSerializer.Parse(TelemetryBatch.Parser, BuffersExtensions.ToArray(in payload));
            return batches.Writer.WriteAsync(batch, ct).AsTask();
        };

        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithTcpServer(_broker.Host, _broker.Port)
                .WithClientId("sim-control-sub")
                .WithCleanSession()
                .WithProtocolVersion(MqttProtocolVersion.V500)
                .Build(),
            ct).ConfigureAwait(false);
        await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder().WithTopicFilter(f => f.WithTopic("sim/+/telemetry")).Build(),
            ct).ConfigureAwait(false);
        return client;
    }

    [Fact]
    public async Task Pause_freezes_sim_time_exactly_and_resume_continues_from_there()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Channel<TelemetryBatch> batches = Channel.CreateUnbounded<TelemetryBatch>();
        using IMqttClient subscriber = await ConnectSubscriberAsync(batches, ct);

        SimControlState control = new();
        PublishLag lag = new(TimeProvider.System);
        using SimulationMetrics metrics = new(lag);
        using TelemetryPublisher publisher = new(
            NullLogger<TelemetryPublisher>.Instance, StubConfig(), new PublishLog(), lag, metrics,
            new NoOpLifetime(), control);

        try
        {
            await publisher.StartAsync(ct);

            TelemetryBatch first = await batches.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            TelemetryBatch second = await batches.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            second.Sequence.ShouldBe(first.Sequence + 1);

            // Pause immediately after observing the second batch - well inside the interval before
            // a third could ever be computed, so there is no race to win: the publisher cannot have
            // started computing batch 3 yet (PublishStubAsync.Pause 0208's loop rechecks Paused only
            // after this interval's own delay finishes).
            control.Pause();

            // Staging only, not the proof: give the real loop several intervals' worth of wall time
            // in which it would have published again had pausing not worked. The assertion below is
            // about CONTENT (the sequence number), not about how long this wait lasted.
            await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds * 3), CancellationToken.None);

            control.Resume();

            TelemetryBatch third = await batches.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            third.Sequence.ShouldBe(second.Sequence + 1, "nothing should have been computed while paused");
            third.SimTimeSeconds.ShouldBe(second.SimTimeSeconds + IntervalSeconds, "sim time must resume exactly where pausing left it");
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Comms_outage_keeps_sim_time_moving_while_suppressing_publication()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Channel<TelemetryBatch> batches = Channel.CreateUnbounded<TelemetryBatch>();
        using IMqttClient subscriber = await ConnectSubscriberAsync(batches, ct);

        SimControlState control = new();
        PublishLag lag = new(TimeProvider.System);
        using SimulationMetrics metrics = new(lag);
        using TelemetryPublisher publisher = new(
            NullLogger<TelemetryPublisher>.Instance, StubConfig(), new PublishLog(), lag, metrics,
            new NoOpLifetime(), control);

        try
        {
            await publisher.StartAsync(ct);

            TelemetryBatch beforeOutage = await batches.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

            control.StartCommsOutage();

            // Staging: let several intervals pass with nothing reaching the broker, so the sequence
            // jump below is unambiguous. Nothing is asserted about this wait itself.
            await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds * 3), CancellationToken.None);

            control.EndCommsOutage();

            TelemetryBatch afterOutage = await batches.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Unlike a pause, sim time and the sequence counter kept advancing while nothing was
            // published - the batch delivered once comms resume arrives already several steps
            // ahead, not one.
            afterOutage.Sequence.ShouldBeGreaterThan(beforeOutage.Sequence + 1);
            afterOutage.SimTimeSeconds.ShouldBeGreaterThan(beforeOutage.SimTimeSeconds + IntervalSeconds);
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completed_scenario_stops_the_host_unless_told_to_hold(bool hold)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string scenarioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(scenarioPath, """
                {
                  "startUtc": "2024-01-01T00:00:00Z", "durationSeconds": 3, "speed": 0,
                  "syntheticCity": { "homeCount": 2, "circuitCount": 1, "transformersPerCircuit": 1, "homesPerTransformer": 2 }
                }
                """, ct);
            IConfiguration config = StubConfig();
            config["SIM_SCENARIO_PATH"] = scenarioPath;
            config["SIM_HOLD_WHEN_COMPLETE"] = hold ? "true" : null;

            SimControlState control = new();
            NoOpLifetime lifetime = new();
            PublishLag lag = new(TimeProvider.System);
            using SimulationMetrics metrics = new(lag);
            using TelemetryPublisher publisher = new(
                NullLogger<TelemetryPublisher>.Instance, config, new PublishLog(), lag, metrics, lifetime, control);

            await publisher.StartAsync(ct);
            await publisher.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), ct);

            control.CompletedAtSeconds.ShouldBe(3);
            lifetime.Stopped.ShouldBe(!hold);
        }
        finally
        {
            File.Delete(scenarioPath);
        }
    }

    private sealed class NoOpLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public bool Stopped { get; private set; }

        public void StopApplication() => Stopped = true;
    }
}
