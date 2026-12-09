using Contracts;
using Contracts.V1;
using Shouldly;
using Xunit;

namespace Contracts.Tests;

/// <summary>
/// PLAN.md 0.4: "Verify snapshots of the serialized byte layout for representative messages, so
/// format changes are visible in review."
/// <para>
/// These snapshots are the point at which a wire-format change stops being invisible. Renumbering
/// a field, changing a type, or reordering in a way that alters encoding will fail here with a
/// byte diff in the PR, even when every round-trip test still passes - because a round-trip is
/// symmetric and cannot notice that both sides changed together.
/// </para>
/// <para>
/// PLAN.md: "Golden files are never updated silently." If one of these fails, the diff must be
/// explained in the PR, and `buf breaking` consulted, before the snapshot is re-approved.
/// </para>
/// </summary>
[Trait("Category", "Contract")]
public class WireFormatSnapshotTests
{
    /// <summary>
    /// Fixed field values on purpose: a snapshot of randomly generated content would change on
    /// every run and prove nothing.
    /// </summary>
    private static string HexDump(ReadOnlySpan<byte> bytes)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < bytes.Length; i++)
        {
            if (i > 0 && i % 16 == 0)
            {
                sb.Append('\n');
            }
            else if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(bytes[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static string Dump<T>(T message)
        where T : Google.Protobuf.IMessage
    {
        using PooledMessage pooled = MessageSerializer.Serialize(message);
        return $"{typeof(T).Name} ({pooled.Length} bytes)\n{HexDump(pooled.Span)}";
    }

    [Fact]
    public Task Representative_messages_have_a_stable_byte_layout()
    {
        var clock = new ClockState
        {
            SimTimeSeconds = 1_800,
            Mode = ClockMode.Scaled,
            SpeedMultiplier = 60.0,
            RunId = 7,
        };

        // Negative power: export, per decision 0001.
        var reading = new DeviceReading
        {
            DeviceId = 1234,
            SimTimeSeconds = 1_800,
            PowerKw = -2.5f,
            StateOfChargeFraction = 0.75f,
            TemperatureC = 21.5f,
            IsHeartbeat = false,
            UnderDispatch = true,
        };

        var batch = new TelemetryBatch
        {
            CircuitId = 42,
            Sequence = 99,
            SimTimeSeconds = 1_800,
        };
        batch.Readings.Add(reading);

        var meter = new MeterInterval
        {
            HomeId = 555,
            IntervalStartSeconds = 1_500,
            IntervalDurationSeconds = 300,
            ImportKwh = 1.25,
            ExportKwh = 0.5,
        };

        var command = new DispatchCommand
        {
            CommandId = 9_001,
            DeviceId = 1234,
            StartTimeSeconds = 1_800,
            DurationSeconds = 900,
            SetpointKw = 5.0f,
        };

        var ack = new DispatchAck
        {
            CommandId = 9_001,
            DeviceId = 1234,
            SimTimeSeconds = 1_801,
            Result = DispatchResult.Partial,
            AcceptedKw = 2.5f,
        };

        var constraint = new GridConstraint
        {
            CircuitId = 42,
            SimTimeSeconds = 1_800,
            Constrained = true,
            LoadingFraction = 1.08f,
            OverloadMinutes = 13.5,
        };

        string dump = string.Join(
            "\n\n",
            Dump(clock),
            Dump(reading),
            Dump(batch),
            Dump(meter),
            Dump(command),
            Dump(ack),
            Dump(constraint));

        return Verify(dump);
    }
}

/// <summary>
/// PLAN.md 0.4: "messages serialized by the previous version still deserialize (plus `buf
/// breaking` in CI)."
/// <para>
/// There is no previous version yet, so this **establishes the baseline** rather than testing
/// against history - a distinction worth being explicit about. The byte strings below were
/// produced by the schema as of this commit and are committed as literals. From now on, a schema
/// change that makes these fail to parse, or parse to different values, is a breaking change: it
/// means data already on the wire or in a database can no longer be read.
/// </para>
/// <para>
/// This complements `buf breaking`, which compares schemas. These bytes test the runtime, which
/// is what actually has to read old data.
/// </para>
/// </summary>
[Trait("Category", "Contract")]
public class BackwardCompatibilityTests
{
    // Captured from the v1 schema at the commit that introduced it, by serializing the messages
    // and printing the result - NOT written by hand. Two of three hand-written attempts were
    // wrong (1800 mis-encoded as 0x90 0x0E, which is 1808), which is what
    // The_committed_byte_strings_still_match_what_this_schema_produces is for.
    //
    // Never regenerate these to make a test pass - that defeats the entire purpose. If the three
    // parse tests below fail, the schema change is breaking and needs a decision record.
    private const string ClockStateV1Base64 = "CIgOEAIZAAAAAAAATkAgBw==";
    private const string DeviceReadingV1Base64 = "CNIJEIgOHQAAIMAlAABAPy0AAKxBOAE=";
    private const string MeterIntervalV1Base64 = "CKsEENwLGKwCIQAAAAAAAPQ/KQAAAAAAAOA/";

    [Fact]
    public void ClockState_serialized_by_v1_still_deserializes()
    {
        byte[] bytes = Convert.FromBase64String(ClockStateV1Base64);
        ClockState parsed = MessageSerializer.Parse(ClockState.Parser, bytes);

        parsed.SimTimeSeconds.ShouldBe(1_800);
        parsed.Mode.ShouldBe(ClockMode.Scaled);
        parsed.SpeedMultiplier.ShouldBe(60.0);
        parsed.RunId.ShouldBe(7u);
    }

    [Fact]
    public void DeviceReading_serialized_by_v1_still_deserializes()
    {
        byte[] bytes = Convert.FromBase64String(DeviceReadingV1Base64);
        DeviceReading parsed = MessageSerializer.Parse(DeviceReading.Parser, bytes);

        parsed.DeviceId.ShouldBe(1234u);
        parsed.SimTimeSeconds.ShouldBe(1_800);
        parsed.PowerKw.ShouldBe(-2.5f);
        parsed.StateOfChargeFraction.ShouldBe(0.75f);
        parsed.TemperatureC.ShouldBe(21.5f);
        parsed.UnderDispatch.ShouldBeTrue();
    }

    [Fact]
    public void MeterInterval_serialized_by_v1_still_deserializes()
    {
        byte[] bytes = Convert.FromBase64String(MeterIntervalV1Base64);
        MeterInterval parsed = MessageSerializer.Parse(MeterInterval.Parser, bytes);

        parsed.HomeId.ShouldBe(555u);
        parsed.IntervalStartSeconds.ShouldBe(1_500);
        parsed.IntervalDurationSeconds.ShouldBe(300u);
        parsed.ImportKwh.ShouldBe(1.25);
        parsed.ExportKwh.ShouldBe(0.5);
    }

    /// <summary>
    /// Guards the three tests above: if the current schema no longer produces these exact bytes,
    /// the literals are stale and the compatibility tests are checking nothing meaningful.
    /// A failure here is informational - the schema changed - whereas a failure above means old
    /// data has become unreadable.
    /// </summary>
    [Fact]
    public void The_committed_byte_strings_still_match_what_this_schema_produces()
    {
        var clock = new ClockState
        {
            SimTimeSeconds = 1_800,
            Mode = ClockMode.Scaled,
            SpeedMultiplier = 60.0,
            RunId = 7,
        };
        using (PooledMessage pooled = MessageSerializer.Serialize(clock))
        {
            Convert.ToBase64String(pooled.Span).ShouldBe(ClockStateV1Base64);
        }

        var reading = new DeviceReading
        {
            DeviceId = 1234,
            SimTimeSeconds = 1_800,
            PowerKw = -2.5f,
            StateOfChargeFraction = 0.75f,
            TemperatureC = 21.5f,
            UnderDispatch = true,
        };
        using (PooledMessage pooled = MessageSerializer.Serialize(reading))
        {
            Convert.ToBase64String(pooled.Span).ShouldBe(DeviceReadingV1Base64);
        }

        var meter = new MeterInterval
        {
            HomeId = 555,
            IntervalStartSeconds = 1_500,
            IntervalDurationSeconds = 300,
            ImportKwh = 1.25,
            ExportKwh = 0.5,
        };
        using (PooledMessage pooled = MessageSerializer.Serialize(meter))
        {
            Convert.ToBase64String(pooled.Span).ShouldBe(MeterIntervalV1Base64);
        }
    }
}
