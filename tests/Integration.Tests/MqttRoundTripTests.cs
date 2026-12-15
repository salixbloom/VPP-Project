using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Contracts;
using Contracts.V1;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using OpenTelemetry.Context.Propagation;
using ServiceDefaults;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Grid;
using Sim.Host;
using Tests.Shared;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// <c>PLAN.md</c> 0.6: "publish/subscribe round trip through a real Mosquitto container."
/// <para>
/// A real broker rather than an in-memory fake, because the things that break here are broker
/// behaviours: topic filter matching, whether MQTT 5 user properties survive a hop, and whether a
/// protobuf payload arrives byte-identical. An in-process double would assert only that the test's
/// own assumptions are self-consistent.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection(MosquittoCollectionDefinition.Name)]
public sealed class MqttRoundTripTests
{
    /// <summary>
    /// How long a drain loop may go <b>without receiving anything</b> before it is declared hung.
    /// <para>
    /// <b>An idle budget, not a total one, and that distinction is the whole point.</b> These loops
    /// previously shared one <c>CancelAfter</c> covering an entire drain - 45 s for 10,000
    /// acknowledgements. That is a wall-clock throughput assertion wearing a liveness guard's
    /// clothing, and it bit: the dispatch-burst test passed alone in 27 s and failed at 45 s
    /// whenever the Aspire <c>EndToEnd</c> suite ran in the same invocation and competed for
    /// Docker, which is exactly the combination CI's <c>docker-tests</c> job runs. Nothing about
    /// the behaviour under test had changed - only the machine's load - which is precisely what
    /// <c>AGENTS.md</c>'s "no wall-clock time in tests" rule exists to prevent.
    /// </para>
    /// <para>
    /// Re-arming after every message instead means a drain may take as long as the host needs,
    /// while a genuine stall - a message that never arrives, a deadlocked publisher - still fails
    /// within one budget rather than hanging the suite. The assertions that carry the test's
    /// meaning are unchanged: every acknowledgement arrives, in order, with the right contents,
    /// and the outbox reaches zero.
    /// </para>
    /// </summary>
    private static readonly TimeSpan IdleBudget = TimeSpan.FromSeconds(30);

    private readonly MosquittoContainer _broker;

    public MqttRoundTripTests(MosquittoContainer broker) => _broker = broker;

    private async Task<IMqttClient> ConnectAsync(string clientId, Action<IMqttClient>? configure = null)
    {
        IMqttClient client = new MqttClientFactory().CreateMqttClient();
        configure?.Invoke(client);

        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithTcpServer(_broker.Host, _broker.Port)
                .WithClientId(clientId)
                .WithCleanSession()
                .WithProtocolVersion(MqttProtocolVersion.V500)
                .Build(),
            TestContext.Current.CancellationToken).ConfigureAwait(false);

        client.IsConnected.ShouldBeTrue("the test cannot mean anything if the broker refused us");
        return client;
    }

    [Fact]
    public async Task Rated_city_circuit_edges_reach_a_real_broker_in_order()
    {
        using IMqttClient subscriber = await ConnectAsync("grid-edge-sub");
        using IMqttClient publisher = await ConnectAsync("grid-edge-pub");
        CancellationToken token = TestContext.Current.CancellationToken;
        Channel<GridConstraint> received = Channel.CreateUnbounded<GridConstraint>();
        subscriber.ApplicationMessageReceivedAsync += args =>
        {
            GridConstraint value = MessageSerializer.Parse(GridConstraint.Parser, args.ApplicationMessage.Payload.ToArray());
            args.ApplicationMessage.Topic.ShouldBe(Topics.Constraints(value.CircuitId));
            return received.Writer.WriteAsync(value, token).AsTask();
        };
        await subscriber.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(filter => filter.WithTopic("sim/+/constraints")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)).Build(), token);

        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(Sim.Core.Cities.DeviceKind.SolarPv, [0]).Build();
        SimState state = new(city) { IrradianceWPerM2 = 900f };
        GridMonitor grid = new(new GridRatings([10f], [1f], [100f]));
        RatedGridRun run = new(new ReferenceEngine(state, gridObserver: grid), grid);

        async Task Send(MqttApplicationMessage message, CancellationToken ct) =>
            await RatedGridRun.PublishAsync(publisher, message, ct);

        await run.StepAndPublishAsync(Send, token);
        await run.StepAndPublishAsync(Send, token);
        state.IrradianceWPerM2 = 0;
        await run.StepAndPublishAsync(Send, token);

        GridConstraint entered = await received.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), token);
        GridConstraint cleared = await received.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), token);
        entered.CircuitId.ShouldBe(1u);
        entered.Constrained.ShouldBeTrue();
        entered.SimTimeSeconds.ShouldBe(1);
        entered.OverloadMinutes.ShouldBe(1d / 60);
        cleared.CircuitId.ShouldBe(1u);
        cleared.Constrained.ShouldBeFalse();
        cleared.SimTimeSeconds.ShouldBe(3);
        cleared.LoadingFraction.ShouldBe(0);
        cleared.OverloadMinutes.ShouldBe(2d / 60);
    }

    [Fact]
    public async Task City_output_waits_for_a_slow_puback_and_reaches_the_broker_without_gaps()
    {
        using IMqttClient subscriber = await ConnectAsync("city-lag-sub");
        CancellationToken token = TestContext.Current.CancellationToken;
        Channel<MqttApplicationMessage> received = Channel.CreateUnbounded<MqttApplicationMessage>();
        subscriber.ApplicationMessageReceivedAsync += args => received.Writer.WriteAsync(args.ApplicationMessage, token).AsTask();
        await subscriber.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(filter => filter.WithTopic("sim/#").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .Build(), token);

        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int holdNextAcknowledgement = 0;
        using IMqttClient publisher = await ConnectAsync("city-lag-pub", client => client.InspectPacketAsync += args =>
        {
            const byte PubAckHeader = 0x40;
            if (args.Buffer.Length > 0 && args.Buffer[0] == PubAckHeader
                && Interlocked.Exchange(ref holdNextAcknowledgement, 0) == 1)
            {
                held.TrySetResult();
                return release.Task;
            }

            return Task.CompletedTask;
        });

        City city = new TestCityBuilder().WithTransformer(0, 1).WithTransformer(1, 1)
            .WithDevice(Sim.Core.Cities.DeviceKind.BaseLoad, [0, 1]).Build();
        SimState state = new(city);
        DeviceCommunications link = new(state);
        ManualTimestamp clock = new();
        PublishLag lag = new(clock);
        CityRun run = new(new ReferenceEngine(state, communications: link), link, lag);
        async Task Send(MqttApplicationMessage message, CancellationToken ct) =>
            await RatedGridRun.PublishAsync(publisher, message, ct);

        for (int i = 1; i < 300; i++)
        {
            await run.StepAndPublishAsync(Send, null, null, token);
        }

        Volatile.Write(ref holdNextAcknowledgement, 1);
        Task pending = run.StepAndPublishAsync(Send, null, null, token);
        try
        {
            await held.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            clock.Advance(7);
            pending.IsCompleted.ShouldBeFalse("the real broker's PUBACK is still held");
            state.SimTimeSeconds.ShouldBe(300);
            lag.Snapshot().PendingMessages.ShouldBe(4);
            lag.Snapshot().OldestPendingSeconds.ShouldBe(7);
        }
        finally
        {
            release.TrySetResult();
        }

        await pending.WaitAsync(TimeSpan.FromSeconds(20), token);
        lag.Snapshot().ShouldBe(new PublishLagSnapshot(0, 0, 7, 7));
        await run.StepAndPublishAsync(Send, null, null, token);
        await Send(new MqttApplicationMessageBuilder().WithTopic(Topics.Clock)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build(), token);

        Dictionary<uint, List<ulong>> sequences = new() { [1] = [], [2] = [] };
        List<MeterBatch> meters = [];
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(IdleBudget);
        while (true)
        {
            MqttApplicationMessage message = await received.Reader.ReadAsync(deadline.Token);
            deadline.CancelAfter(IdleBudget);   // Progress resets the clock: see IdleBudget.
            if (message.Topic == Topics.Clock)
            {
                break;
            }

            Topics.TryParse(message.Topic, out TopicKind kind, out uint circuit).ShouldBeTrue();
            if (kind == TopicKind.Telemetry)
            {
                TelemetryBatch batch = MessageSerializer.Parse(TelemetryBatch.Parser, message.Payload.ToArray());
                batch.CircuitId.ShouldBe(circuit);
                sequences[circuit].Add(batch.Sequence);
            }
            else
            {
                kind.ShouldBe(TopicKind.Meters);
                MeterBatch batch = MessageSerializer.Parse(MeterBatch.Parser, message.Payload.ToArray());
                batch.CircuitId.ShouldBe(circuit);
                meters.Add(batch);
            }
        }

        foreach (List<ulong> circuit in sequences.Values)
        {
            circuit.ShouldBe(Enumerable.Range(1, 301).Select(i => (ulong)i));
        }

        meters.Select(batch => batch.CircuitId).ShouldBe([1u, 2u]);
        meters.ShouldAllBe(batch => batch.Sequence == 1 && batch.SimTimeSeconds == 300);
        meters.SelectMany(batch => batch.Intervals).Select(interval => interval.HomeId).ShouldBe([1u, 2u]);
        meters.SelectMany(batch => batch.Intervals).ShouldAllBe(interval => interval.ImportKwh > 0 && interval.ExportKwh == 0);
    }

    [Fact]
    public async Task Citywide_dispatch_drains_all_acknowledgements_after_bounded_backpressure()
    {
        const int Circuits = 20;
        const int HomesPerCircuit = 500;
        const int Homes = Circuits * HomesPerCircuit;
        TestCityBuilder builder = new();
        for (int circuit = 0; circuit < Circuits; circuit++)
        {
            for (int transformer = 0; transformer < 25; transformer++)
            {
                builder.WithTransformer(circuit, 20);
            }
        }

        City city = builder.WithDevice(Sim.Core.Cities.DeviceKind.Battery, Enumerable.Range(0, Homes)).Build();
        SimState state = new(city);
        DeviceCommunications link = new(state);
        ManualTimestamp clock = new();
        PublishLag lag = new(clock);
        CityRun run = new(new EventDrivenEngine(state, communications: link), link, lag, null);
        using IMqttClient publisher = await ConnectAsync("dispatch-burst-publisher");
        using IMqttClient subscriber = await ConnectAsync("dispatch-burst-subscriber");
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(IdleBudget);
        CancellationToken ct = deadline.Token;
        Channel<(uint Circuit, DispatchAck Ack)> received = Channel.CreateUnbounded<(uint, DispatchAck)>();
        subscriber.ApplicationMessageReceivedAsync += args =>
        {
            if (Topics.TryParse(args.ApplicationMessage.Topic, out TopicKind kind, out uint circuit) && kind == TopicKind.Acks)
            {
                DispatchAck ack = MessageSerializer.Parse(DispatchAck.Parser, args.ApplicationMessage.Payload.ToArray());
                return received.Writer.WriteAsync((circuit, ack), ct).AsTask();
            }

            return Task.CompletedTask;
        };
        MqttClientSubscribeOptionsBuilder subscription = new();
        for (uint circuit = 1; circuit <= Circuits; circuit++)
        {
            subscription.WithTopicFilter(filter => filter.WithTopic(Topics.Acks(circuit))
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        }

        await subscriber.SubscribeAsync(subscription.Build(), ct);
        for (uint id = 1; id <= Homes; id++)
        {
            uint circuit = ((id - 1) / HomesPerCircuit) + 1;
            run.QueueCommand(Topics.Dispatch(circuit), new DispatchCommand
            {
                CommandId = id,
                DeviceId = id,
                StartTimeSeconds = 0,
                DurationSeconds = 3,
                SetpointKw = 2f,
            }).ShouldBeTrue();
        }

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool held = false;
        async Task Send(MqttApplicationMessage message, CancellationToken cancellationToken)
        {
            if (!held)
            {
                held = true;
                await release.Task.WaitAsync(cancellationToken);
            }

            await RatedGridRun.PublishAsync(publisher, message, cancellationToken);
        }

        Task burst = run.StepAndPublishAsync(Send, null, null, ct);
        try
        {
            held.ShouldBeTrue();
            clock.Advance(1);
            lag.Snapshot().ShouldBe(new PublishLagSnapshot(Homes + Circuits, 1, 0, 0));
            state.SimTimeSeconds.ShouldBe(1);
            burst.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.SetResult();
        }

        await burst;

        // Re-arm before the drain so the loop starts with a full budget however long the burst
        // itself took. Without this the prefix - subscribe, queue 10,000 commands, release, await
        // the burst - would eat into the first read's allowance.
        deadline.CancelAfter(IdleBudget);

        for (uint id = 1; id <= Homes; id++)
        {
            (uint circuit, DispatchAck ack) = await received.Reader.ReadAsync(ct);

            // Progress resets the clock: see IdleBudget. Draining 10,000 acks is allowed to take
            // as long as it takes, provided it never STALLS for a whole budget.
            deadline.CancelAfter(IdleBudget);

            circuit.ShouldBe(((id - 1) / HomesPerCircuit) + 1);
            ack.CommandId.ShouldBe(id);
            ack.DeviceId.ShouldBe(id);
            ack.Result.ShouldBe(DispatchResult.Accepted);
            ack.SimTimeSeconds.ShouldBe(0);
            ack.AcceptedKw.ShouldBe(2f);
        }

        lag.Snapshot().ShouldBe(new PublishLagSnapshot(0, 0, 1, 1));
        await run.StepAndPublishAsync(Send, null, null, ct);
        state.SimTimeSeconds.ShouldBe(2);
        lag.Snapshot().PendingMessages.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatch_subscription_preserves_live_retain_flags_and_skips_retained_replays(bool retainedBeforeSubscribe)
    {
        using IMqttClient source = await ConnectAsync("dispatch-retain-source");
        using IMqttClient receiver = await ConnectAsync("dispatch-retain-receiver");
        CancellationToken ct = TestContext.Current.CancellationToken;
        string topic = Topics.Dispatch(retainedBeforeSubscribe ? 12u : 13u);
        Channel<MqttApplicationMessage> messages = Channel.CreateUnbounded<MqttApplicationMessage>();
        receiver.ApplicationMessageReceivedAsync += args => messages.Writer.WriteAsync(args.ApplicationMessage, ct).AsTask();
        async Task Publish(string value, bool retain)
        {
            MqttApplicationMessage publication = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(value)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainFlag(retain)
                .Build();
            await RatedGridRun.PublishAsync(source, publication, ct);
        }

        try
        {
            if (retainedBeforeSubscribe)
            {
                await Publish("old", retain: true);
            }

            await receiver.SubscribeAsync(TelemetryPublisher.CreateDispatchSubscription(), ct);
            await Publish("live retained", retain: true);
            await Publish("live ordinary", retain: false);

            MqttApplicationMessage first = await messages.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            Encoding.UTF8.GetString(first.Payload.ToArray()).ShouldBe("live retained");
            first.Retain.ShouldBeTrue();
            MqttApplicationMessage second = await messages.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            Encoding.UTF8.GetString(second.Payload.ToArray()).ShouldBe("live ordinary");
            second.Retain.ShouldBeFalse();
        }
        finally
        {
            await Publish(string.Empty, retain: true);
        }
    }

    private sealed class ManualTimestamp : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        internal void Advance(int seconds) => _ticks += seconds * TimeSpan.TicksPerSecond;
    }

    private static TelemetryBatch SampleBatch() => new()
    {
        CircuitId = 42,
        Sequence = 7,
        SimTimeSeconds = 1800,
        Readings =
        {
            new DeviceReading
            {
                DeviceId = 1,
                SimTimeSeconds = 1800,
                PowerKw = 3.5f,
                StateOfChargeFraction = 0.6f,
                IsHeartbeat = true,
            },

            // Negative: exporting, per decision 0001's sign convention. Included so the round trip
            // would catch an encoding that mangles the sign.
            new DeviceReading
            {
                DeviceId = 2,
                SimTimeSeconds = 1800,
                PowerKw = -2.25f,
            },
        },
    };

    [Fact]
    public async Task A_published_batch_arrives_byte_identical_and_parses_back()
    {
        const uint CircuitId = 42;
        string topic = Topics.Telemetry(CircuitId);

        using IMqttClient subscriber = await ConnectAsync("round-trip-sub");
        using IMqttClient publisher = await ConnectAsync("round-trip-pub");

        TaskCompletionSource<byte[]> received =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        string? receivedTopic = null;

        subscriber.ApplicationMessageReceivedAsync += args =>
        {
            receivedTopic = args.ApplicationMessage.Topic;
            ReadOnlySequence<byte> payload = args.ApplicationMessage.Payload;
            received.TrySetResult(BuffersExtensions.ToArray(in payload));
            return Task.CompletedTask;
        };

        // The wildcard the real ingest subscribes to, not the exact topic: this also tests that
        // the filter matches the topic layout from decision 0005.
        await subscriber.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(f => f.WithTopic("sim/+/telemetry"))
            .Build(),
            TestContext.Current.CancellationToken);

        TelemetryBatch sent = SampleBatch();
        byte[] expected;
        using (PooledMessage pooled = MessageSerializer.Serialize(sent))
        {
            expected = pooled.Span.ToArray();
        }

        await publisher.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(expected)
            .Build(),
            TestContext.Current.CancellationToken);

        byte[] actual = await received.Task.WaitAsync(
            TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        receivedTopic.ShouldBe(topic);
        actual.ShouldBe(expected, "the broker must not alter the payload");

        // Parsed back, not just compared: equal bytes would still be worthless if the schema could
        // not read them.
        TelemetryBatch parsed = MessageSerializer.Parse(TelemetryBatch.Parser, actual);
        parsed.CircuitId.ShouldBe(42u);
        parsed.Sequence.ShouldBe(7ul);
        parsed.SimTimeSeconds.ShouldBe(1800);
        parsed.Readings.Count.ShouldBe(2);
        parsed.Readings[0].PowerKw.ShouldBe(3.5f);
        parsed.Readings[1].PowerKw.ShouldBe(-2.25f);
        parsed.ShouldBe(sent);
    }

    /// <summary>
    /// The trace-propagation mechanism the end-to-end trace assertion depends on. Tested here
    /// against a real broker because the question is whether MQTT 5 user properties survive the
    /// hop - which no in-process test can answer.
    /// </summary>
    [Fact]
    public async Task Trace_context_survives_the_broker_and_links_publish_to_receive()
    {
        string topic = Topics.Telemetry(42);

        using IMqttClient subscriber = await ConnectAsync("trace-sub");
        using IMqttClient publisher = await ConnectAsync("trace-pub");

        TaskCompletionSource<Dictionary<string, string>> carrierReceived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        subscriber.ApplicationMessageReceivedAsync += args =>
        {
            Dictionary<string, string> carrier = new(StringComparer.Ordinal);
            foreach (MqttUserProperty property in args.ApplicationMessage.UserProperties ?? [])
            {
                carrier[property.Name] = property.ReadValueAsString();
            }

            carrierReceived.TrySetResult(carrier);
            return Task.CompletedTask;
        };

        await subscriber.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(f => f.WithTopic(topic))
            .Build(),
            TestContext.Current.CancellationToken);

        // An ActivitySource with no listener returns null from StartActivity, so the test registers
        // one. Without it there would be no trace context to propagate and the assertions below
        // would pass vacuously.
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == TelemetryNames.SimActivitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using ActivitySource source = new(TelemetryNames.SimActivitySource);

        string expectedTraceId;
        string expectedSpanId;

        using (Activity? publishActivity = source.StartActivity("publish telemetry batch"))
        {
            publishActivity.ShouldNotBeNull("no activity means nothing to propagate");
            expectedTraceId = publishActivity.TraceId.ToHexString();
            expectedSpanId = publishActivity.SpanId.ToHexString();

            Dictionary<string, string> carrier = [];
            TraceContextCarrier.Inject(carrier);
            carrier.ShouldContainKey("traceparent");

            MqttApplicationMessageBuilder message = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(new byte[] { 1, 2, 3 });

            foreach (KeyValuePair<string, string> field in carrier)
            {
                message.WithUserProperty(
                    field.Key,
                    new ReadOnlyMemory<byte>(Encoding.ASCII.GetBytes(field.Value)));
            }

            await publisher.PublishAsync(message.Build(), TestContext.Current.CancellationToken);
        }

        Dictionary<string, string> delivered =
            await carrierReceived.Task.WaitAsync(
                TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        delivered.ShouldContainKey("traceparent", "MQTT 5 user properties must survive the broker");

        PropagationContext extracted = TraceContextCarrier.Extract(delivered);

        extracted.ActivityContext.TraceId.ToHexString().ShouldBe(expectedTraceId);
        extracted.ActivityContext.SpanId.ToHexString().ShouldBe(expectedSpanId);
        extracted.ActivityContext.IsRemote.ShouldBeTrue();

        // The consumer span really does join the publisher's trace, which is the claim PLAN.md's
        // end-to-end trace assertion rests on.
        using Activity? receiveActivity = source.StartActivity(
            "receive telemetry batch", ActivityKind.Consumer, extracted.ActivityContext);

        receiveActivity.ShouldNotBeNull();
        receiveActivity.TraceId.ToHexString().ShouldBe(expectedTraceId);
        receiveActivity.ParentSpanId.ToHexString().ShouldBe(expectedSpanId);
    }
}
