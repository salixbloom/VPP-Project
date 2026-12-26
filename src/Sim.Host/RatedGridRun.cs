using Contracts;
using Contracts.V1;
using MQTTnet;
using MQTTnet.Protocol;
using Sim.Core.Engine;
using Sim.Grid;

namespace Sim.Host;

/// <summary>Advances a rated city and publishes the completed step's constraint changes.</summary>
internal sealed class RatedGridRun(ReferenceEngine engine, GridMonitor grid)
{
    private int _nextTransition;

    internal async Task StepAndPublishAsync(
        Func<MqttApplicationMessage, CancellationToken, Task> publish, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_nextTransition == grid.Transitions.Length)
        {
            engine.Step();
            _nextTransition = 0;
        }

        // Never overwrite this step's changes before they are acknowledged. A retry of this
        // operation resumes at the failed message and does not replay the simulation step.
        while (_nextTransition < grid.Transitions.Length)
        {
            GridTransition change = grid.Transitions[_nextTransition];
            await publish(BuildMessage(change, engine.State.CircuitNetKw[(int)change.CircuitId - 1]), cancellationToken).ConfigureAwait(false);
            _nextTransition++;
        }
    }

    internal static async Task PublishAsync(
        IMqttClient client, MqttApplicationMessage message, CancellationToken cancellationToken)
    {
        MqttClientPublishResult result = await client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new IOException($"Broker rejected {message.Topic} with {result.ReasonCode}.");
        }
    }

    private static MqttApplicationMessage BuildMessage(GridTransition change, double netKw)
    {
        using PooledMessage payload = MessageSerializer.Serialize(CreateConstraint(change, netKw));
        return new MqttApplicationMessageBuilder()
            .WithTopic(Topics.Constraints(change.CircuitId))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithPayload(payload.Span.ToArray())
            .Build();
    }

    internal static GridConstraint CreateConstraint(GridTransition change, double netKw) => new()
    {
        CircuitId = change.CircuitId,
        SimTimeSeconds = change.SimTimeSeconds,
        Constrained = change.Loading.Overloaded,
        LoadingFraction = change.Loading.LoadingFraction,
        OverloadMinutes = change.Loading.OverloadMinutes,
        RelievedByDischarge = change.Loading.Overloaded && netKw > 0,
    };
}
