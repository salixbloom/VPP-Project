using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using Vpp.Fleet;

namespace Vpp.Ingest;

/// <summary>
/// Subscribes to every circuit's grid-constraint transitions and feeds
/// <see cref="CircuitConstraintTracker"/> - <c>PLAN-phase2.md</c> 2.5 (decision 0057). No gap
/// detection: <c>GridConstraint</c> carries no sequence number, because it is published only on
/// a transition rather than on a schedule (decision 0048's gap machinery assumes the latter).
/// </summary>
internal sealed partial class ConstraintSubscriber : BackgroundService
{
    /// <summary>Subscribes to every circuit's constraint transitions: ingest does not know how many circuits exist.</summary>
    private const string ConstraintsWildcard = "sim/+/constraints";

    private readonly ILogger<ConstraintSubscriber> _logger;
    private readonly IConfiguration _config;
    private readonly CircuitConstraintTracker _constraints;
    private readonly IngestReadiness? _readiness;

    public ConstraintSubscriber(
        ILogger<ConstraintSubscriber> logger, IConfiguration config, CircuitConstraintTracker constraints,
        IngestReadiness? readiness = null)
    {
        _logger = logger;
        _config = config;
        _constraints = constraints;
        _readiness = readiness;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        MqttConnection.RunSubscriptionAsync(
            _config, $"vpp-ingest-constraints-{Environment.ProcessId}", ConstraintsWildcard, OnMessageAsync, _readiness,
            LogConnected, LogBrokerNotReady, LogSubscribed, stoppingToken);

    private Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        string topic = args.ApplicationMessage.Topic;

        if (!Topics.TryParse(topic, out TopicKind kind, out uint circuitId) || kind != TopicKind.Constraints)
        {
            LogUnexpectedTopic(topic);
            return Task.CompletedTask;
        }

        ReadOnlySpan<byte> payload = MqttConnection.PayloadOf(args.ApplicationMessage);

        if (!MessageSerializer.TryParse(GridConstraint.Parser, payload, out GridConstraint? constraint)
            || constraint is null)
        {
            LogMalformed(topic, payload.Length);
            return Task.CompletedTask;
        }

        _constraints.Record(constraint);
        LogRecorded(circuitId, constraint.Constrained, constraint.LoadingFraction);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to broker at {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Subscribed to {TopicFilter}")]
    private partial void LogSubscribed(string topicFilter);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Circuit {CircuitId} constraint transition: constrained={Constrained} loading={LoadingFraction}")]
    private partial void LogRecorded(uint circuitId, bool constrained, float loadingFraction);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Unexpected topic {Topic} delivered to the constraints subscription")]
    private partial void LogUnexpectedTopic(string topic);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Malformed payload on {Topic} ({ByteCount} bytes); dropped")]
    private partial void LogMalformed(string topic, int byteCount);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Broker at {Host}:{Port} not ready (attempt {Attempt}): {Reason}")]
    private partial void LogBrokerNotReady(string host, int port, int attempt, string reason);
}
