using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using ServiceDefaults;

namespace Sim.Host;

/// <summary>
/// Publishes a fake <see cref="TelemetryBatch"/> every interval, which is all <c>PLAN.md</c> 0.6
/// asks of <c>Sim.Host</c> - the real engine arrives in Phase 1.
/// <para>
/// The point of the stub is to prove the pipeline end to end: a batch serialized through
/// <see cref="MessageSerializer"/>, published on the topic layout from decision 0005, received by
/// <c>Vpp.Ingest</c>, with one trace spanning publish and receive.
/// </para>
/// </summary>
internal sealed partial class TelemetryPublisher : BackgroundService
{
    private static readonly ActivitySource Activity = new(TelemetryNames.SimActivitySource);
    private static readonly Meter Meter = new(TelemetryNames.SimMeter);
    private static readonly Counter<long> BatchesPublished =
        Meter.CreateCounter<long>("sim.batches_published", "batches", "Telemetry batches published");

    /// <summary>The one circuit the stub pretends to simulate.</summary>
    private const uint CircuitId = 1;

    private const int MaxConnectAttempts = 30;

    private readonly ILogger<TelemetryPublisher> _logger;
    private readonly IConfiguration _config;
    private readonly PublishLog _log;

    private ulong _sequence;
    private long _simTimeSeconds;

    public TelemetryPublisher(
        ILogger<TelemetryPublisher> logger, IConfiguration config, PublishLog log)
    {
        _logger = logger;
        _config = config;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string host = _config["MQTT_BROKER_HOST"] ?? "localhost";
        int port = int.TryParse(_config["MQTT_BROKER_PORT"], out int p) ? p : 1883;

        // Decision 0004 fixes market and meter intervals at 5 min, but a stub emitting one
        // message every five minutes would make the end-to-end test glacial. Deliberately short
        // and configurable; the real publisher in 1.11 uses the real interval.
        int intervalSeconds =
            int.TryParse(_config["PUBLISH_INTERVAL_SECONDS"], out int i) ? i : 2;

        var factory = new MqttClientFactory();
        using IMqttClient client = factory.CreateMqttClient();

        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"sim-host-{Environment.ProcessId}")
            .WithCleanSession()
            // MQTT 5 is required, not merely preferred: user properties carry the W3C trace
            // context, and 3.1.1 has no equivalent. Falling back would silently break the
            // publish-to-receive trace that PLAN.md 0.6 asserts.
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        await ConnectWithRetryAsync(client, options, host, port, stoppingToken)
            .ConfigureAwait(false);

        string topic = Topics.Telemetry(CircuitId);
        LogPublishing(topic, intervalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            using Activity? activity = Activity.StartActivity("publish telemetry batch");
            TelemetryBatch batch = NextBatch(intervalSeconds);

            activity?.SetTag("circuit.id", batch.CircuitId);
            activity?.SetTag("batch.sequence", batch.Sequence);
            activity?.SetTag("batch.readings", batch.Readings.Count);

            byte[] payload = Serialize(batch);

            MqttApplicationMessageBuilder messageBuilder = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(payload);

            // Attach the trace context so ingest can continue this trace rather than start its
            // own. MQTT carries nothing like HTTP's traceparent header by itself.
            Dictionary<string, string> carrier = [];
            TraceContextCarrier.Inject(carrier);
            foreach (KeyValuePair<string, string> field in carrier)
            {
                // The string overload is obsolete in MQTTnet 5; trace context is ASCII, and
                // W3C traceparent is defined over US-ASCII, so the encoding is exact rather than
                // lossy.
                messageBuilder.WithUserProperty(
                    field.Key, new ReadOnlyMemory<byte>(Encoding.ASCII.GetBytes(field.Value)));
            }

            await client.PublishAsync(messageBuilder.Build(), stoppingToken)
                .ConfigureAwait(false);

            BatchesPublished.Add(1);
            _log.Record(batch.Sequence, activity);
            LogPublished(batch.Sequence, batch.CircuitId, batch.SimTimeSeconds);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (client.IsConnected)
        {
            await client.DisconnectAsync(cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Serializes in its own scope and copies the bytes out.
    /// <para>
    /// <see cref="PooledMessage"/> is a <c>ref struct</c>, so it cannot cross the <c>await</c> of
    /// an async publish - the compiler rejects it (CS4007), which is exactly the protection
    /// decision 0030 wanted. The consequence is honest and worth stating: on this path the pooled
    /// serializer buys nothing, because the payload must be copied to a heap array that outlives
    /// the await anyway. Pooling pays off where batches are built and measured synchronously
    /// (PLAN.md 1.11), not at the MQTT boundary.
    /// </para>
    /// </summary>
    private static byte[] Serialize(TelemetryBatch batch)
    {
        using PooledMessage pooled = MessageSerializer.Serialize(batch);
        return pooled.Span.ToArray();
    }

    /// <summary>
    /// The broker container may not accept connections when this service starts: Aspire starts
    /// resources concurrently, so retrying is the normal path rather than an error case.
    /// </summary>
    private async Task ConnectWithRetryAsync(
        IMqttClient client, MqttClientOptions options, string host, int port, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await client.ConnectAsync(options, ct).ConfigureAwait(false);
                LogConnected(host, port);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= MaxConnectAttempts)
                {
                    throw;
                }

                LogBrokerNotReady(host, port, attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
    }

    private TelemetryBatch NextBatch(int intervalSeconds)
    {
        _sequence++;
        _simTimeSeconds += intervalSeconds;

        var batch = new TelemetryBatch
        {
            CircuitId = CircuitId,
            Sequence = _sequence,
            SimTimeSeconds = _simTimeSeconds,
        };

        // Two fake devices. Signs follow decision 0001: the battery draws, the PV exports.
        batch.Readings.Add(new DeviceReading
        {
            DeviceId = 1,
            SimTimeSeconds = _simTimeSeconds,
            PowerKw = 3.5f,
            StateOfChargeFraction = 0.6f,
            IsHeartbeat = true,
        });
        batch.Readings.Add(new DeviceReading
        {
            DeviceId = 2,
            SimTimeSeconds = _simTimeSeconds,
            PowerKw = -2.25f,
            IsHeartbeat = true,
        });

        return batch;
    }

    // Source-generated logging: CA1848 is an error under latest-all, and these are on a path that
    // runs every interval.
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Publishing telemetry to {Topic} every {IntervalSeconds}s")]
    private partial void LogPublishing(string topic, int intervalSeconds);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Published batch {Sequence} for circuit {CircuitId} at sim time {SimTimeSeconds}s")]
    private partial void LogPublished(ulong sequence, uint circuitId, long simTimeSeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
