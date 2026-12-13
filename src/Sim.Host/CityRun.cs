using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Contracts;
using Contracts.V1;
using Google.Protobuf;
using MQTTnet;
using MQTTnet.Protocol;
using ServiceDefaults;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Grid;

namespace Sim.Host;

/// <summary>Steps one city, retaining the complete output until every broker acknowledgement arrives.</summary>
internal sealed class CityRun(
    ReferenceEngine engine, DeviceCommunications communications, PublishLag lag, GridMonitor? grid = null)
{
    private const int TelemetryPublishWindow = 16;

    private readonly CityTelemetry _telemetry = new(engine.State, communications);
    private readonly bool[] _confirmedTelemetry = new bool[engine.State.City.CircuitCount];
    private readonly List<Task> _telemetryWindow = new(TelemetryPublishWindow);
    private readonly ConcurrentQueue<DeviceCommand> _incoming = new();
    private readonly List<Publication> _outbox = [];
    private int _next;

    internal static CityRun Load(string cityPath, string? gridPath, PublishLag lag)
    {
        string path = Path.GetFullPath(cityPath);
        SimState state = new(CityFile.ReadFile(path));
        string sibling = Path.Combine(Path.GetDirectoryName(path)!, "grid.csv");
        string? ratingPath = string.IsNullOrWhiteSpace(gridPath) ? File.Exists(sibling) ? sibling : null : gridPath;
        GridMonitor? grid = ratingPath is null ? null : new GridMonitor(GridRatings.Load(state.City, ratingPath));
        DeviceCommunications link = new(state);
        ReferenceEngine engine = new(state, communications: link, gridObserver: grid);
        return new CityRun(engine, link, lag, grid);
    }

    internal bool HasGrid => grid is not null;

    internal bool QueueCommand(string topic, DispatchCommand command)
    {
        if (!Topics.TryParse(topic, out TopicKind kind, out uint circuitId) || kind != TopicKind.Dispatch
            || !_telemetry.IsDeviceOnCircuit(command.DeviceId, circuitId)
            || command.CommandId == 0 || command.DurationSeconds == 0
            || command.StartTimeSeconds > long.MaxValue - command.DurationSeconds
            || !float.IsFinite(command.SetpointKw))
        {
            return false;
        }

        _incoming.Enqueue(new DeviceCommand(command.CommandId, command.DeviceId, command.StartTimeSeconds,
            command.DurationSeconds, command.SetpointKw));
        return true;
    }

    internal async Task StepAndPublishAsync(
        Func<MqttApplicationMessage, CancellationToken, Task> send,
        Action<TelemetryBatch, Activity?>? reportPublished, ActivitySource? activitySource,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_outbox.Count == _next)
        {
            _outbox.Clear();
            Array.Clear(_confirmedTelemetry);
            _next = 0;
            // Limit this boundary to commands already queued when it began.
            int ready = _incoming.Count;
            for (int i = 0; i < ready && _incoming.TryDequeue(out DeviceCommand command); i++)
            {
                communications.Receive(command);
            }

            engine.Step();
            SealGridTransitions();
            _telemetry.Collect(_outbox);
            lag.Seal(_outbox.Count);
        }

        while (_next < _outbox.Count)
        {
            Publication publication = _outbox[_next];
            if (publication.Message is TelemetryBatch)
            {
                int end = _next;
                while (end < _outbox.Count && end - _next < TelemetryPublishWindow
                    && _outbox[end].Message is TelemetryBatch batch)
                {
                    if (!_confirmedTelemetry[batch.CircuitId - 1])
                    {
                        _telemetryWindow.Add(PublishTelemetryAsync(_outbox[end], batch, send, reportPublished,
                            activitySource, cancellationToken));
                    }

                    end++;
                }

                try
                {
                    await Task.WhenAll(_telemetryWindow).ConfigureAwait(false);
                }
                finally
                {
                    _telemetryWindow.Clear();
                }

                _next = end;
            }
            else
            {
                await SendAsync(publication, send, null, cancellationToken).ConfigureAwait(false);
                _next++;
                lag.Acknowledge();
            }
        }
    }

    private async Task PublishTelemetryAsync(
        Publication publication, TelemetryBatch batch, Func<MqttApplicationMessage, CancellationToken, Task> send,
        Action<TelemetryBatch, Activity?>? reportPublished, ActivitySource? activitySource, CancellationToken ct)
    {
        using Activity? activity = activitySource?.StartActivity("publish telemetry batch");
        activity?.SetTag("circuit.id", batch.CircuitId);
        activity?.SetTag("batch.sequence", batch.Sequence);
        activity?.SetTag("batch.readings", batch.Readings.Count);
        await SendAsync(publication, send, activity, ct).ConfigureAwait(false);
        _confirmedTelemetry[batch.CircuitId - 1] = true;
        lag.Acknowledge();
        reportPublished?.Invoke(batch, activity);
    }

    private void SealGridTransitions()
    {
        if (grid is null)
        {
            return;
        }

        foreach (GridTransition change in grid.Transitions)
        {
            _outbox.Add(new Publication(Topics.Constraints(change.CircuitId), RatedGridRun.CreateConstraint(change)));
        }
    }

    private static async Task SendAsync(
        Publication publication, Func<MqttApplicationMessage, CancellationToken, Task> send,
        Activity? activity, CancellationToken ct)
    {
        int size = publication.Message.CalculateSize();
        byte[] payload = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            publication.Message.WriteTo(payload.AsSpan(0, size));
            MqttApplicationMessageBuilder builder = new MqttApplicationMessageBuilder()
                .WithTopic(publication.Topic)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithPayloadSegment(new ArraySegment<byte>(payload, 0, size));
            if (activity is not null)
            {
                Dictionary<string, string> carrier = [];
                TraceContextCarrier.Inject(carrier);
                foreach (KeyValuePair<string, string> entry in carrier)
                {
                    builder.WithUserProperty(entry.Key, new ReadOnlyMemory<byte>(Encoding.ASCII.GetBytes(entry.Value)));
                }
            }

            await send(builder.Build(), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }
}
