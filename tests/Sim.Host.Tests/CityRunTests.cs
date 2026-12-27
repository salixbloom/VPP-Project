using System.Buffers;
using Contracts;
using Contracts.V1;
using MQTTnet;
using MQTTnet.Protocol;
using Shouldly;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Grid;
using Tests.Shared;
using Xunit;

namespace Sim.Host.Tests;

public sealed class CityRunTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Operational_outage_skips_telemetry_and_clock_but_preserves_meter_intervals()
    {
        SimState state = new(new TestCityBuilder().WithTransformer(0, 1).Build());
        DeviceCommunications link = new(state);
        PublishLag lag = new(new ManualTimestamp());
        CityRun run = new(new ReferenceEngine(state, communications: link), link, lag);
        List<string> topics = [];
        CancellationToken ct = TestContext.Current.CancellationToken;
        Task Send(MqttApplicationMessage message, CancellationToken _)
        {
            topics.Add(message.Topic);
            return Task.CompletedTask;
        }

        for (int second = 1; second <= 300; second++)
        {
            await run.StepAndPublishAsync(Send, null, null, ct, suppressOperationalTelemetry: true, clockSpeed: 5);
        }

        state.SimTimeSeconds.ShouldBe(300);
        topics.ShouldBe([Topics.Meters(1)]);
        lag.Snapshot().PendingMessages.ShouldBe(0);
        await run.StepAndPublishAsync(Send, null, null, ct, clockSpeed: 5);
        topics.ShouldBe([Topics.Meters(1), Topics.Telemetry(1), Topics.Clock]);
        state.SimTimeSeconds.ShouldBe(301);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task A_failed_publish_retries_only_the_unacknowledged_messages_and_holds_simulation_time()
    {
        SimState state = new(new TestCityBuilder().WithTransformer(0, 1).WithTransformer(1, 1).Build());
        DeviceCommunications link = new(state);
        ManualTimestamp clock = new();
        PublishLag lag = new(clock);
        CityRun city = new(new ReferenceEngine(state, communications: link), link, lag);
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<(uint Circuit, ulong Sequence)> observed = [];
        byte[]? lostPayload = null;

        Task Send(MqttApplicationMessage message, CancellationToken token)
        {
            token.ShouldBe(ct);
            message.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.AtLeastOnce);
            byte[] payload = message.Payload.ToArray();
            TelemetryBatch batch = MessageSerializer.Parse(TelemetryBatch.Parser, payload);
            if (batch.CircuitId == 2 && batch.Sequence == 1)
            {
                if (lostPayload is null)
                {
                    lostPayload = payload;
                    return Task.FromException(new IOException("delayed broker acknowledgement"));
                }

                payload.ShouldBe(lostPayload);
            }

            observed.Add((batch.CircuitId, batch.Sequence));
            return Task.CompletedTask;
        }

        await Should.ThrowAsync<IOException>(() => city.StepAndPublishAsync(Send, null, null, ct));
        state.SimTimeSeconds.ShouldBe(1);
        observed.ShouldBe([(1u, 1UL)]);
        clock.Advance(6);
        lag.Snapshot().ShouldBe(new PublishLagSnapshot(1, 6, 0, 0));

        await city.StepAndPublishAsync(Send, null, null, ct);
        state.SimTimeSeconds.ShouldBe(1);
        observed.ShouldBe([(1u, 1UL), (2u, 1UL)]);
        lag.Snapshot().ShouldBe(new PublishLagSnapshot(0, 0, 6, 6));

        await city.StepAndPublishAsync(Send, null, null, ct);
        state.SimTimeSeconds.ShouldBe(2);
        observed.ShouldBe([(1u, 1UL), (2u, 1UL), (1u, 2UL), (2u, 2UL)]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task A_slow_circuit_does_not_hold_up_the_others()
    {
        const int Circuits = 40;
        TestCityBuilder builder = new();
        for (int circuit = 0; circuit < Circuits; circuit++)
        {
            builder.WithTransformer(circuit, 1);
        }

        SimState state = new(builder.Build());
        DeviceCommunications link = new(state);
        CityRun city = new(new ReferenceEngine(state, communications: link), link, new PublishLag(new ManualTimestamp()));
        List<TaskCompletionSource> waiting = [];
        Task Send(MqttApplicationMessage _, CancellationToken token)
        {
            TaskCompletionSource acknowledgement = new();
            waiting.Add(acknowledgement);
            return acknowledgement.Task;
        }

        Task step = city.StepAndPublishAsync(Send, null, null, TestContext.Current.CancellationToken);
        waiting.Count.ShouldBe(16);

        // The first message stays unacknowledged while every other circuit goes out, 16 at a time at most.
        for (int message = 1; message < Circuits; message++)
        {
            waiting.Count.ShouldBe(Math.Min(message + 15, Circuits));
            waiting[message].SetResult();
        }

        waiting.Count.ShouldBe(Circuits);
        step.IsCompleted.ShouldBeFalse();
        waiting[0].SetResult();
        await step;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task A_failed_circuit_does_not_replay_circuits_that_were_confirmed()
    {
        TestCityBuilder builder = new();
        for (int circuit = 0; circuit < 18; circuit++)
        {
            builder.WithTransformer(circuit, 1);
        }

        SimState state = new(builder.Build());
        DeviceCommunications link = new(state);
        PublishLag lag = new(new ManualTimestamp());
        CityRun city = new(new ReferenceEngine(state, communications: link), link, lag);
        List<uint> confirmed = [];
        bool failed = false;
        Task Send(MqttApplicationMessage message, CancellationToken _)
        {
            TelemetryBatch batch = MessageSerializer.Parse(TelemetryBatch.Parser, message.Payload.ToArray());
            batch.Sequence.ShouldBe(1UL);
            if (batch.CircuitId == 1 && !failed)
            {
                failed = true;
                return Task.FromException(new IOException("first circuit was not acknowledged"));
            }

            confirmed.Add(batch.CircuitId);
            return Task.CompletedTask;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await Should.ThrowAsync<IOException>(() => city.StepAndPublishAsync(Send, null, null, ct));
        confirmed.ShouldBe(Enumerable.Range(2, 17).Select(id => (uint)id));
        lag.Snapshot().PendingMessages.ShouldBe(1);
        state.SimTimeSeconds.ShouldBe(1);

        await city.StepAndPublishAsync(Send, null, null, ct);
        confirmed.Order().ShouldBe(Enumerable.Range(1, 18).Select(id => (uint)id));
        lag.Snapshot().PendingMessages.ShouldBe(0);
        state.SimTimeSeconds.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Routes_commands_by_registered_circuit_and_publishes_the_simulated_ack()
    {
        SimState state = new(new TestCityBuilder().WithTransformer(0, 1).WithTransformer(1, 1)
            .WithDevice(Sim.Core.Cities.DeviceKind.Battery, [1]).Build());
        DeviceCommunications link = new(state);
        CityRun city = new(new ReferenceEngine(state, communications: link), link, new PublishLag(TimeProvider.System));
        uint id = state.City.Devices[0].DeviceIds[0];
        DispatchCommand command = new() { CommandId = 41, DeviceId = id, DurationSeconds = 5, SetpointKw = 2 };
        city.QueueCommand(Topics.Dispatch(1), command).ShouldBeFalse();
        city.QueueCommand(Topics.Dispatch(2), command).ShouldBeTrue();
        List<DispatchAck> acks = [];
        await city.StepAndPublishAsync((message, _) =>
        {
            if (message.Topic == Topics.Acks(2))
            {
                acks.Add(MessageSerializer.Parse(DispatchAck.Parser, message.Payload.ToArray()));
            }

            return Task.CompletedTask;
        }, null, null, TestContext.Current.CancellationToken);

        acks.Single().ShouldBe(new DispatchAck
        {
            CommandId = 41,
            DeviceId = id,
            SimTimeSeconds = 0,
            Result = DispatchResult.Accepted,
            AcceptedKw = 2,
        });
        state.CircuitNetKw.ToArray().ShouldBe([0d, 2d]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Publishes_only_edges_and_retries_failed_message_before_the_next_step()
    {
        SimState state = new(new TestCityBuilder().WithTransformer(0, 1).WithTransformer(1, 1)
            .WithDevice(Sim.Core.Cities.DeviceKind.SolarPv, [0, 1]).Build());
        GridMonitor grid = new(new GridRatings([1f, 1f], [1f, 1f], [100f]));
        DeviceCommunications link = new(state);
        CityRun run = new(new ReferenceEngine(state, communications: link, gridObserver: grid), link,
            new PublishLag(new ManualTimestamp()), grid);
        List<GridConstraint> received = [];
        CancellationToken token = TestContext.Current.CancellationToken;

        Task Accept(MqttApplicationMessage message, CancellationToken ct)
        {
            ct.ShouldBe(token);
            Topics.TryParse(message.Topic, out TopicKind kind, out _).ShouldBeTrue();
            if (kind != TopicKind.Constraints)
            {
                return Task.CompletedTask;
            }

            GridConstraint constraint = MessageSerializer.Parse(GridConstraint.Parser, message.Payload.ToArray());
            message.Topic.ShouldBe(Topics.Constraints(constraint.CircuitId));
            message.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.AtLeastOnce);
            message.Retain.ShouldBeFalse();
            received.Add(constraint);
            return Task.CompletedTask;
        }

        await run.StepAndPublishAsync(Accept, null, null, token);
        received.ShouldBeEmpty();

        state.IrradianceWPerM2 = 900f;
        await Should.ThrowAsync<IOException>(() => run.StepAndPublishAsync((message, ct) =>
            message.Topic == Topics.Constraints(2)
                ? Task.FromException(new IOException("broker unavailable"))
                : Accept(message, ct), null, null, token));
        received.Select(value => value.CircuitId).ShouldBe([1u]);
        state.SimTimeSeconds.ShouldBe(2);

        await run.StepAndPublishAsync(Accept, null, null, token);
        received.Select(value => value.CircuitId).ShouldBe([1u, 2u]);
        received.ShouldAllBe(value => value.Constrained && value.SimTimeSeconds == 2
            && value.LoadingFraction > 1 && value.OverloadMinutes == 1d / 60);
        state.SimTimeSeconds.ShouldBe(2, "retry drains the existing step");

        await run.StepAndPublishAsync(Accept, null, null, token);
        received.Count.ShouldBe(2, "persistent overload has no new edge");

        state.IrradianceWPerM2 = 0f;
        await run.StepAndPublishAsync(Accept, null, null, token);
        received.Count.ShouldBe(4);
        received.Skip(2).ShouldAllBe(value => !value.Constrained && value.SimTimeSeconds == 4
            && value.LoadingFraction == 0 && value.OverloadMinutes == 2d / 60);
    }

    private sealed class ManualTimestamp : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        internal void Advance(int seconds) => _ticks += seconds * TimeSpan.TicksPerSecond;
    }
}
