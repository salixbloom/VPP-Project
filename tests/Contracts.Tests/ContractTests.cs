using System.Buffers;
using Contracts;
using Contracts.V1;
using CsCheck;
using Google.Protobuf;
using Shouldly;
using Xunit;

namespace Contracts.Tests;

/// <summary>
/// PLAN.md 0.4: "every message type round-trips through serialize then deserialize unchanged."
/// Fields are generated rather than hand-picked, so the test covers the ranges the conventions
/// allow - full <see cref="uint"/> ids (decision 0005), negative power for export
/// (decision 0001), <see cref="float"/> state and <see cref="double"/> energy (decision 0007).
/// </summary>
[Trait("Category", "Contract")]
public class MessageRoundTripTests
{
    private static readonly Gen<uint> Ids = Gen.UInt;
    private static readonly Gen<long> SimTimes = Gen.Long[0L, 4_000_000_000L];
    private static readonly Gen<float> PowerKw = Gen.Float[-100.0f, 100.0f];

    private static T RoundTrip<T>(MessageParser<T> parser, T message)
        where T : IMessage<T>
    {
        using PooledMessage pooled = MessageSerializer.Serialize(message);
        return MessageSerializer.Parse(parser, pooled.Span);
    }

    [Fact]
    public void ClockState_round_trips()
    {
        Gen.Select(SimTimes, Ids).Sample((simTime, runId) =>
        {
            var original = new ClockState
            {
                SimTimeSeconds = simTime,
                Mode = ClockMode.Scaled,
                SpeedMultiplier = 60.0,
                RunId = runId,
            };

            return RoundTrip(ClockState.Parser, original).Equals(original);
        });
    }

    [Fact]
    public void DeviceReading_round_trips_including_negative_power()
    {
        Gen.Select(Ids, SimTimes, PowerKw).Sample((deviceId, simTime, powerKw) =>
        {
            var original = new DeviceReading
            {
                DeviceId = deviceId,
                SimTimeSeconds = simTime,
                PowerKw = powerKw,
                StateOfChargeFraction = 0.5f,
                TemperatureC = 21.5f,
                IsHeartbeat = true,
                UnderDispatch = false,
            };

            return RoundTrip(DeviceReading.Parser, original).Equals(original);
        });
    }

    [Fact]
    public void TelemetryBatch_round_trips_with_nested_readings()
    {
        Gen.Select(Ids, Gen.ULong).Sample((circuitId, sequence) =>
        {
            var original = new TelemetryBatch
            {
                CircuitId = circuitId,
                Sequence = sequence,
                SimTimeSeconds = 1_800L,
            };
            original.Readings.Add(new DeviceReading { DeviceId = 1, PowerKw = -2.5f });
            original.Readings.Add(new DeviceReading { DeviceId = 2, PowerKw = 7.25f });

            return RoundTrip(TelemetryBatch.Parser, original).Equals(original);
        });
    }

    [Fact]
    public void MeterInterval_round_trips_with_double_energy()
    {
        Gen.Select(Ids, Gen.Double[0.0, 1_000_000.0]).Sample((homeId, importKwh) =>
        {
            var original = new MeterInterval
            {
                HomeId = homeId,
                IntervalStartSeconds = 300L,
                IntervalDurationSeconds = 300,
                ImportKwh = importKwh,
                ExportKwh = 0.125,
            };

            return RoundTrip(MeterInterval.Parser, original).Equals(original);
        });
    }

    [Fact]
    public void DispatchCommand_and_Ack_round_trip()
    {
        Gen.Select(Gen.ULong, Ids, PowerKw).Sample((commandId, deviceId, setpointKw) =>
        {
            var command = new DispatchCommand
            {
                CommandId = commandId,
                DeviceId = deviceId,
                StartTimeSeconds = 600L,
                DurationSeconds = 900,
                SetpointKw = setpointKw,
            };

            var ack = new DispatchAck
            {
                CommandId = commandId,
                DeviceId = deviceId,
                SimTimeSeconds = 601L,
                Result = DispatchResult.Partial,
                AcceptedKw = setpointKw / 2.0f,
            };

            return RoundTrip(DispatchCommand.Parser, command).Equals(command)
                && RoundTrip(DispatchAck.Parser, ack).Equals(ack);
        });
    }

    [Fact]
    public void GridConstraint_and_registry_messages_round_trip()
    {
        var constraint = new GridConstraint
        {
            CircuitId = 42,
            SimTimeSeconds = 7_200L,
            Constrained = true,
            LoadingFraction = 1.08f,
            OverloadMinutes = 13.5,
        };
        RoundTrip(GridConstraint.Parser, constraint).ShouldBe(constraint);

        var registry = new Registry { RunId = 3 };
        registry.Homes.Add(new HomeInfo
        {
            HomeId = 1,
            TransformerId = 2,
            CircuitId = 3,
            SubstationId = 4,
        });
        registry.Devices.Add(new DeviceInfo
        {
            DeviceId = 10,
            HomeId = 1,
            Kind = DeviceKind.Battery,
            MaxChargeKw = 5.0f,
            MaxDischargeKw = 5.0f,
            CapacityKwh = 13.5,
            ReserveFloorFraction = 0.2f,
            Enrolled = true,
            MaxEventsPerDay = 2,
            MaxEventDurationSeconds = 3_600,
        });
        RoundTrip(Registry.Parser, registry).ShouldBe(registry);
    }
}

/// <summary>
/// PLAN.md 0.4: "random and truncated byte arrays never crash the deserializer; they produce a
/// clear error."
/// </summary>
[Trait("Category", "Contract")]
public class MalformedInputTests
{
    [Fact]
    public void Random_bytes_never_crash_and_report_a_clear_error()
    {
        Gen.Byte.Array[0, 64].Sample(bytes =>
        {
            // Either it happens to parse - protobuf is permissive, and some random byte strings
            // are valid - or it throws exactly ContractFormatException. Anything else, including
            // a raw InvalidProtocolBufferException escaping the contract boundary, fails.
            try
            {
                MessageSerializer.Parse(TelemetryBatch.Parser, bytes);
                return true;
            }
            catch (ContractFormatException ex)
            {
                return ex.Message.Contains("TelemetryBatch", StringComparison.Ordinal);
            }
        });
    }

    [Fact]
    public void Truncating_a_valid_message_never_crashes()
    {
        var batch = new TelemetryBatch { CircuitId = 7, Sequence = 99, SimTimeSeconds = 300 };
        batch.Readings.Add(new DeviceReading { DeviceId = 1, PowerKw = 3.5f, TemperatureC = 20f });

        using PooledMessage pooled = MessageSerializer.Serialize(batch);
        byte[] full = pooled.Span.ToArray();

        for (int length = 0; length < full.Length; length++)
        {
            Span<byte> truncated = full.AsSpan(0, length);
            try
            {
                MessageSerializer.Parse(TelemetryBatch.Parser, truncated);
            }
            catch (ContractFormatException)
            {
                // Expected for most lengths.
            }
        }
    }

    [Fact]
    public void TryParse_returns_false_instead_of_throwing()
    {
        // 0xFF is not a valid field tag, so this is reliably malformed.
        byte[] garbage = [0xFF, 0xFF, 0xFF, 0xFF];
        MessageSerializer.TryParse(ClockState.Parser, garbage, out ClockState? parsed)
            .ShouldBeFalse();
        parsed.ShouldBeNull();
    }

    [Fact]
    public void Parse_wraps_the_protobuf_exception_rather_than_leaking_it()
    {
        byte[] garbage = [0xFF, 0xFF, 0xFF, 0xFF];
        var ex = Should.Throw<ContractFormatException>(
            () => MessageSerializer.Parse(ClockState.Parser, garbage));
        ex.InnerException.ShouldBeOfType<InvalidProtocolBufferException>();
    }
}

/// <summary>
/// PLAN.md 0.4: "Topic helpers produce and parse topics correctly for all ID ranges."
/// </summary>
[Trait("Category", "Contract")]
public class TopicTests
{
    [Fact]
    public void Fixed_topics_match_the_layout_in_plan_0_4()
    {
        Topics.Clock.ShouldBe("sim/clock");
        Topics.Progress.ShouldBe("vpp/progress");
        Topics.Registry.ShouldBe("sim/registry");
        Topics.Telemetry(5).ShouldBe("sim/5/telemetry");
        Topics.Meters(5).ShouldBe("sim/5/meters");
        Topics.Acks(5).ShouldBe("sim/5/acks");
        Topics.Constraints(5).ShouldBe("sim/5/constraints");
        Topics.Dispatch(5).ShouldBe("vpp/dispatch/5");
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(uint.MaxValue)]
    public void Edge_ids_round_trip(uint circuitId)
    {
        AssertRoundTrip(Topics.Telemetry(circuitId), TopicKind.Telemetry, circuitId);
        AssertRoundTrip(Topics.Meters(circuitId), TopicKind.Meters, circuitId);
        AssertRoundTrip(Topics.Acks(circuitId), TopicKind.Acks, circuitId);
        AssertRoundTrip(Topics.Constraints(circuitId), TopicKind.Constraints, circuitId);
        AssertRoundTrip(Topics.Dispatch(circuitId), TopicKind.Dispatch, circuitId);
    }

    [Fact]
    public void Citywide_topics_parse_with_no_circuit()
    {
        AssertRoundTrip(Topics.Clock, TopicKind.Clock, 0);
        AssertRoundTrip(Topics.Registry, TopicKind.Registry, 0);
        AssertRoundTrip(Topics.Progress, TopicKind.Progress, 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sim/")]
    [InlineData("sim/5")]
    [InlineData("sim/5/")]
    [InlineData("sim/5/unknown")]
    [InlineData("sim/+/telemetry")]       // MQTT wildcard
    [InlineData("sim/#")]                 // MQTT wildcard
    [InlineData("sim/05/telemetry")]      // leading zero would not round-trip
    [InlineData("sim/-1/telemetry")]      // negative
    [InlineData("sim/ 5/telemetry")]      // whitespace
    [InlineData("sim/4294967296/telemetry")] // uint.MaxValue + 1
    [InlineData("vpp/dispatch/")]
    [InlineData("vpp/dispatch/x")]
    [InlineData("other/5/telemetry")]
    public void Malformed_topics_are_rejected(string? topic)
    {
        Topics.TryParse(topic, out TopicKind kind, out uint circuitId).ShouldBeFalse();
        kind.ShouldBe(TopicKind.Unknown);
        circuitId.ShouldBe(0u);
    }

    private static void AssertRoundTrip(string topic, TopicKind expectedKind, uint expectedId)
    {
        Topics.TryParse(topic, out TopicKind kind, out uint circuitId).ShouldBeTrue(topic);
        kind.ShouldBe(expectedKind, topic);
        circuitId.ShouldBe(expectedId, topic);
    }
}

/// <summary>
/// PLAN.md 0.4: "Topic helpers produce and parse topics correctly for all ID ranges" - as a
/// property over arbitrary ids rather than only the hand-picked edges above.
/// </summary>
[Trait("Category", "Property")]
public class TopicPropertyTests
{
    [Fact]
    public void Every_builder_round_trips_for_any_uint_id()
    {
        Gen.UInt.Sample(id =>
            Round(Topics.Telemetry(id), TopicKind.Telemetry, id)
            && Round(Topics.Meters(id), TopicKind.Meters, id)
            && Round(Topics.Acks(id), TopicKind.Acks, id)
            && Round(Topics.Constraints(id), TopicKind.Constraints, id)
            && Round(Topics.Dispatch(id), TopicKind.Dispatch, id));

        static bool Round(string topic, TopicKind expectedKind, uint expectedId) =>
            Topics.TryParse(topic, out TopicKind kind, out uint id)
            && kind == expectedKind
            && id == expectedId;
    }

    [Fact]
    public void Parsing_arbitrary_strings_never_throws_and_never_yields_an_unknown_kind()
    {
        Gen.String.Sample(s =>
        {
            // Rejecting a random string is fine. What must never happen is a *successful* parse
            // that reports TopicKind.Unknown, or one whose topic does not rebuild identically -
            // either would mean the parser accepted something the builders cannot produce.
            if (!Topics.TryParse(s, out TopicKind kind, out uint circuitId))
            {
                return true;
            }

            if (kind == TopicKind.Unknown)
            {
                return false;
            }

            string rebuilt = kind switch
            {
                TopicKind.Clock => Topics.Clock,
                TopicKind.Registry => Topics.Registry,
                TopicKind.Telemetry => Topics.Telemetry(circuitId),
                TopicKind.Meters => Topics.Meters(circuitId),
                TopicKind.Acks => Topics.Acks(circuitId),
                TopicKind.Constraints => Topics.Constraints(circuitId),
                TopicKind.Dispatch => Topics.Dispatch(circuitId),
                TopicKind.Progress => Topics.Progress,
                _ => string.Empty,
            };

            return string.Equals(rebuilt, s, StringComparison.Ordinal);
        });
    }
}

/// <summary>
/// PLAN.md 0.4: serializer helpers must not allocate per message on hot paths. This checks the
/// pooled buffer is actually returned and reused, which is the part a reviewer cannot see.
/// </summary>
[Trait("Category", "Contract")]
public class PooledSerializerTests
{
    [Fact]
    public void Serialized_span_length_matches_the_protobuf_size()
    {
        var reading = new DeviceReading { DeviceId = 7, PowerKw = -1.5f };
        using PooledMessage pooled = MessageSerializer.Serialize(reading);

        pooled.Length.ShouldBe(reading.CalculateSize());
        pooled.Span.Length.ShouldBe(pooled.Length);
    }

    [Fact]
    public void Repeated_serialization_reuses_pooled_arrays()
    {
        var reading = new DeviceReading { DeviceId = 7, PowerKw = -1.5f };

        // Warm the pool so the first rent is not counted.
        using (PooledMessage warm = MessageSerializer.Serialize(reading))
        {
        }

        // Nothing allocating may appear inside the measured loop. An earlier version of this
        // test called ShouldBeGreaterThan here, which allocates about 128 bytes per iteration -
        // so it measured Shouldly rather than the serializer. Accumulate into a local instead and
        // assert afterwards.
        const int Iterations = 1_000;
        long before = GC.GetAllocatedBytesForCurrentThread();
        int totalLength = 0;
        for (int i = 0; i < Iterations; i++)
        {
            using PooledMessage pooled = MessageSerializer.Serialize(reading);
            totalLength += pooled.Length;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"// {Iterations} pooled serializations allocated {allocated} bytes");

        totalLength.ShouldBe(Iterations * reading.CalculateSize());
        allocated.ShouldBe(0, "pooled serialization must not allocate per message");
    }

    [Fact]
    public void Serialize_rejects_a_null_message()
    {
        Should.Throw<ArgumentNullException>(() => MessageSerializer.Serialize(null!));
    }
}
