using System.Buffers;
using System.Diagnostics;
using System.Text;
using Contracts;
using Contracts.V1;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using OpenTelemetry.Context.Propagation;
using ServiceDefaults;
using Shouldly;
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
    private readonly MosquittoContainer _broker;

    public MqttRoundTripTests(MosquittoContainer broker) => _broker = broker;

    private async Task<IMqttClient> ConnectAsync(string clientId)
    {
        IMqttClient client = new MqttClientFactory().CreateMqttClient();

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
