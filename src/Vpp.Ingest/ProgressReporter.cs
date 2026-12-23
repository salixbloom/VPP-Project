using Contracts;
using Contracts.V1;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace Vpp.Ingest;

/// <summary>
/// The simulated time each stream has been processed up to. The latest, not the highest: a
/// restarted simulation begins again from zero.
/// </summary>
internal sealed class IngestProgressTracker : IDisposable
{
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly Lock _gate = new();
    private long _telemetry;
    private long _meters;

    internal void TelemetryProcessed(long simTimeSeconds) => Set(ref _telemetry, simTimeSeconds);
    internal void MetersProcessed(long simTimeSeconds) => Set(ref _meters, simTimeSeconds);

    // A stream that cannot be received must not hold the simulation back.
    internal void TelemetryDisconnected() => Set(ref _telemetry, 0);
    internal void MetersDisconnected() => Set(ref _meters, 0);

    internal IngestProgress Snapshot()
    {
        lock (_gate)
        {
            return new IngestProgress { TelemetrySimTimeSeconds = _telemetry, MeterSimTimeSeconds = _meters };
        }
    }

    /// <summary>Returns when there is something new, or after <paramref name="longest"/>.</summary>
    internal Task WaitForChangeAsync(TimeSpan longest, CancellationToken ct) => _changed.WaitAsync(longest, ct);

    public void Dispose() => _changed.Dispose();

    private void Set(ref long field, long value)
    {
        lock (_gate)
        {
            if (field == value)
            {
                return;
            }

            field = value;
            if (_changed.CurrentCount == 0)
            {
                _changed.Release();
            }
        }
    }
}

/// <summary>
/// Publishes <see cref="IngestProgress"/> whenever it changes, and every second regardless so the
/// simulation can tell a busy VPP from an absent one (decision 0083).
/// </summary>
internal sealed partial class ProgressReporter(
    ILogger<ProgressReporter> logger, IConfiguration config, IngestProgressTracker progress) : BackgroundService
{
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string host = config["MQTT_BROKER_HOST"] ?? "localhost";
        int port = int.TryParse(config["MQTT_BROKER_PORT"], out int p) ? p : 1883;
        using IMqttClient client = new MqttClientFactory().CreateMqttClient();
        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"vpp-ingest-progress-{Environment.ProcessId}")
            .WithCleanSession()
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .Build();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!client.IsConnected)
                    {
                        await MqttConnection.ConnectWithRetryAsync(
                            client, options, host, port, LogConnected, LogBrokerNotReady, stoppingToken).ConfigureAwait(false);
                    }

                    await progress.WaitForChangeAsync(Heartbeat, stoppingToken).ConfigureAwait(false);
                    await client.PublishAsync(new MqttApplicationMessageBuilder()
                        .WithTopic(Topics.Progress)
                        .WithPayload(progress.Snapshot().ToByteArray())
                        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                        .Build(), stoppingToken).ConfigureAwait(false);
                }
                catch (MqttCommunicationException exception)
                {
                    LogLost(exception);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }

        if (client.IsConnected)
        {
            await client.DisconnectAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Reporting ingest progress to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not report ingest progress; reconnecting")]
    private partial void LogLost(Exception exception);
}
