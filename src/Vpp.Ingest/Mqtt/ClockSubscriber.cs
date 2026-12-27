using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using ServiceDefaults;

namespace Vpp.Ingest;

/// <summary>
/// Subscribes to <c>sim/clock</c> and keeps <see cref="ClockTracker"/> current. No gap detection
/// and no channel - the clock is a single always-current value (decision 0054), not an
/// accumulating stream.
/// </summary>
internal sealed partial class ClockSubscriber : BackgroundService
{
    private readonly ILogger<ClockSubscriber> _logger;
    private readonly IConfiguration _config;
    private readonly ClockTracker _clock;
    private readonly IngestReadiness? _readiness;

    public ClockSubscriber(ILogger<ClockSubscriber> logger, IConfiguration config, ClockTracker clock,
        IngestReadiness? readiness = null)
    {
        _logger = logger;
        _config = config;
        _clock = clock;
        _readiness = readiness;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        MqttConnection.RunSubscriptionAsync(
            _config, $"vpp-ingest-clock-{Environment.ProcessId}", Topics.Clock, OnMessageAsync, _readiness,
            LogConnected, LogBrokerNotReady, LogSubscribed, stoppingToken);

    // Includes the forecast and the scheduled calls, which run when the clock moves.
    private static readonly Stage AdvanceStage = StageTimings.Stage("clock/forecast and scheduled calls");

    private Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        ReadOnlySpan<byte> payload = MqttConnection.PayloadOf(args.ApplicationMessage);

        if (!MessageSerializer.TryParse(ClockState.Parser, payload, out ClockState? state) || state is null)
        {
            LogMalformed(payload.Length);
            return Task.CompletedTask;
        }

        using (AdvanceStage.Measure())
        {
            _clock.Advance(state.SimTimeSeconds);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Subscribed to {TopicFilter}")]
    private partial void LogSubscribed(string topicFilter);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Malformed clock payload ({ByteCount} bytes); dropped")]
    private partial void LogMalformed(int byteCount);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
