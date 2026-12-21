using System.Buffers;
using System.Threading.Channels;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;
using Shouldly;
using Vpp.Dispatch;
using Vpp.Fleet;
using Vpp.Ingest;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// Decision 0055 against a real broker: a published command actually reaches
/// <c>vpp/dispatch/{circuit}</c>, and an ack reporting occupant override actually excludes the
/// device from the next request - the one test exercising the full dispatch+ack wiring rather
/// than <c>Vpp.Dispatch.Tests</c>' pure logic in isolation.
/// </summary>
[Trait("Category", "Integration")]
[Collection(MosquittoCollectionDefinition.Name)]
public sealed class DispatchIntegrationTests
{
    private readonly MosquittoContainer _broker;

    public DispatchIntegrationTests(MosquittoContainer broker) => _broker = broker;

    private IConfiguration BrokerConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection([
            new("MQTT_BROKER_HOST", _broker.Host),
            new("MQTT_BROKER_PORT", _broker.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ])
        .Build();

    [Fact]
    public async Task A_dispatched_command_reaches_its_circuit_and_a_later_opt_out_excludes_the_device()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Homes = { new HomeInfo { HomeId = 1, CircuitId = 7 } },
            Devices =
            {
                new DeviceInfo
                {
                    DeviceId = 42,
                    HomeId = 1,
                    Enrolled = true,
                    MaxChargeKw = 5f,
                    MaxDischargeKw = 5f,
                },
            },
        });
        FleetState fleetState = new(registry);
        fleetState.Record(new DeviceReading { DeviceId = 42, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });

        EventHistory history = new();
        Dispatcher dispatcher = new(registry, fleetState, history);

        using AckSubscriber ackSubscriber = new(NullLogger<AckSubscriber>.Instance, BrokerConfig(), history);
        using DispatchPublisherService publisherService = new(
            NullLogger<DispatchPublisherService>.Instance, BrokerConfig(), dispatcher);

        IHostedService[] services = [ackSubscriber, publisherService];
        foreach (IHostedService service in services)
        {
            await service.StartAsync(ct);
        }

        try
        {
            // A plain subscriber on the circuit's own dispatch topic - the thing a real device
            // would be listening on.
            using IMqttClient circuitListener = new MqttClientFactory().CreateMqttClient();
            await circuitListener.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithTcpServer(_broker.Host, _broker.Port)
                    .WithClientId("circuit-7-listener")
                    .WithCleanSession()
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .Build(),
                ct);

            Channel<DispatchCommand> received = Channel.CreateUnbounded<DispatchCommand>();
            circuitListener.ApplicationMessageReceivedAsync += args =>
            {
                ReadOnlySequence<byte> payload = args.ApplicationMessage.Payload;
                DispatchCommand command = MessageSerializer.Parse(
                    DispatchCommand.Parser, BuffersExtensions.ToArray(in payload));
                return received.Writer.WriteAsync(command, ct).AsTask();
            };
            await circuitListener.SubscribeAsync(
                new MqttClientSubscribeOptionsBuilder().WithTopicFilter(f => f.WithTopic(Topics.Dispatch(7))).Build(),
                ct);

            IReadOnlyList<DispatchOutcome> firstAttempt =
                await publisherService.DispatchAsync([42], -2f, startTimeSeconds: 0, durationSeconds: 300, ct);

            firstAttempt.Single().Denial.ShouldBe(DenialReason.None);
            ulong issuedCommandId = firstAttempt.Single().Command!.CommandId;

            DispatchCommand arrived = await received.Reader.ReadAsync(ct).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(20), ct);
            arrived.CommandId.ShouldBe(issuedCommandId);
            arrived.DeviceId.ShouldBe(42u);
            arrived.SetpointKw.ShouldBe(-2f);
            arrived.DurationSeconds.ShouldBe(300u);

            // Simulate the device's own ack reporting occupant override - exactly what a real
            // device would publish, which AckSubscriber above is listening for.
            using IMqttClient devicePublisher = new MqttClientFactory().CreateMqttClient();
            await devicePublisher.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithTcpServer(_broker.Host, _broker.Port)
                    .WithClientId("device-42-ack-publisher")
                    .WithCleanSession()
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .Build(),
                ct);

            DispatchAck ack = new()
            {
                CommandId = issuedCommandId,
                DeviceId = 42,
                SimTimeSeconds = 100,
                Result = DispatchResult.RejectedOccupantOverride,
            };
            byte[] ackPayload;
            using (PooledMessage pooled = MessageSerializer.Serialize(ack))
            {
                ackPayload = pooled.Span.ToArray();
            }

            await devicePublisher.PublishAsync(
                new MqttApplicationMessageBuilder().WithTopic(Topics.Acks(7)).WithPayload(ackPayload).Build(), ct);

            await WaitUntilAsync(() => history.IsKnownOptedOut(42), TimeSpan.FromSeconds(30));
            history.FindAcknowledgement(issuedCommandId).ShouldBe(
                new CommandAcknowledgement(42, DispatchResult.RejectedOccupantOverride, 0));

            IReadOnlyList<DispatchOutcome> secondAttempt =
                await publisherService.DispatchAsync([42], -2f, startTimeSeconds: 200, durationSeconds: 300, ct);

            secondAttempt.Single().Denial.ShouldBe(DenialReason.KnownOptedOut);
            secondAttempt.Single().Command.ShouldBeNull();
        }
        finally
        {
            foreach (IHostedService service in services)
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Decision 0058 against a real broker: an aggregate "deliver X kW" request actually splits
    /// across two devices and both resulting commands reach the circuit's topic - the one test
    /// exercising the real publish path for <see cref="DispatchPublisherService.DispatchTargetAsync"/>
    /// rather than <c>Vpp.Dispatch.Tests</c>' pure logic in isolation.
    /// </summary>
    [Fact]
    public async Task A_target_dispatch_splits_across_two_devices_and_both_commands_reach_the_circuit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Homes =
            {
                new HomeInfo { HomeId = 1, CircuitId = 8 },
                new HomeInfo { HomeId = 2, CircuitId = 8 },
            },
            Devices =
            {
                new DeviceInfo { DeviceId = 43, HomeId = 1, Enrolled = true, MaxChargeKw = 3f, MaxDischargeKw = 3f },
                new DeviceInfo { DeviceId = 44, HomeId = 2, Enrolled = true, MaxChargeKw = 4f, MaxDischargeKw = 4f },
            },
        });
        FleetState fleetState = new(registry);
        fleetState.Record(new DeviceReading { DeviceId = 43, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });
        fleetState.Record(new DeviceReading { DeviceId = 44, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });

        Dispatcher dispatcher = new(registry, fleetState, new EventHistory());
        using DispatchPublisherService publisherService = new(
            NullLogger<DispatchPublisherService>.Instance, BrokerConfig(), dispatcher);

        await publisherService.StartAsync(ct);
        try
        {
            using IMqttClient circuitListener = new MqttClientFactory().CreateMqttClient();
            await circuitListener.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithTcpServer(_broker.Host, _broker.Port)
                    .WithClientId("circuit-8-listener")
                    .WithCleanSession()
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .Build(),
                ct);

            Channel<DispatchCommand> received = Channel.CreateUnbounded<DispatchCommand>();
            circuitListener.ApplicationMessageReceivedAsync += args =>
            {
                ReadOnlySequence<byte> payload = args.ApplicationMessage.Payload;
                DispatchCommand command = MessageSerializer.Parse(
                    DispatchCommand.Parser, BuffersExtensions.ToArray(in payload));
                return received.Writer.WriteAsync(command, ct).AsTask();
            };
            await circuitListener.SubscribeAsync(
                new MqttClientSubscribeOptionsBuilder().WithTopicFilter(f => f.WithTopic(Topics.Dispatch(8))).Build(),
                ct);

            DispatchTargetResult result = await publisherService.DispatchTargetAsync(
                [43, 44], targetKw: 5f, startTimeSeconds: 0, durationSeconds: 300, ct);

            result.AchievedKw.ShouldBe(5f);
            result.Outcomes.Count.ShouldBe(2);

            DispatchCommand first = await received.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct);
            DispatchCommand second = await received.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct);
            Dictionary<uint, float> byDevice = new() { [first.DeviceId] = first.SetpointKw, [second.DeviceId] = second.SetpointKw };

            byDevice.ShouldContainKeyAndValue(44u, -4f, "the larger-capacity device is allocated first");
            byDevice.ShouldContainKeyAndValue(43u, -1f, "the remaining 1 kW backfills to the smaller device");
        }
        finally
        {
            await publisherService.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new(timeout);
        while (!condition())
        {
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Condition not met within {timeout}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        }
    }
}
