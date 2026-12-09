using Contracts;
using Contracts.V1;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Shouldly;
using Xunit;

namespace Contracts.Tests;

/// <summary>
/// PLAN.md 0.4 asks that <b>every</b> message type round-trips. The hand-written tests in
/// <see cref="MessageRoundTripTests"/> cover the messages someone thought to list, which is how
/// <c>MeterBatch</c> was shipped with no test at all while the checkbox was ticked.
/// <para>
/// This enumerates the schema by reflection instead, so a message added in a later phase is
/// covered the moment it exists - or fails this test until it is.
/// </para>
/// </summary>
[Trait("Category", "Contract")]
public class SchemaCoverageTests
{
    /// <summary>All concrete generated message types in the Contracts assembly.</summary>
    private static List<Type> MessageTypes() =>
        typeof(ClockState).Assembly
            .GetTypes()
            .Where(t => t.IsClass
                        && !t.IsAbstract
                        && typeof(IMessage).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

    [Fact]
    public void The_schema_is_discoverable_and_not_empty()
    {
        // Guards every other test here: reflection finding nothing would make them all pass
        // vacuously, which is the failure mode this whole class exists to prevent.
        List<Type> types = MessageTypes();
        types.Count.ShouldBeGreaterThanOrEqualTo(11);
        types.Select(t => t.Name).ShouldContain(nameof(MeterBatch));
    }

    /// <summary>
    /// Round-trips every message type with every singular scalar and enum field set to a
    /// non-default value, so the test exercises real encoding rather than an empty message that
    /// serializes to zero bytes.
    /// <para>
    /// Repeated and nested-message fields are left empty here - they are covered explicitly by
    /// <see cref="MessageRoundTripTests.TelemetryBatch_round_trips_with_nested_readings"/> and the
    /// registry test - so this is coverage of the type set, not of every field combination.
    /// </para>
    /// </summary>
    [Fact]
    public void Every_message_type_round_trips_with_populated_fields()
    {
        foreach (Type type in MessageTypes())
        {
            var message = (IMessage)Activator.CreateInstance(type)!;
            MessageDescriptor descriptor = message.Descriptor;

            int populated = Populate(message, descriptor);

            using PooledMessage pooled = MessageSerializer.Serialize(message);
            IMessage parsed = descriptor.Parser.ParseFrom(pooled.Span);

            parsed.ShouldBe(message, $"{type.Name} did not round-trip");

            // A message whose fields were all skipped would serialize to zero bytes and pass
            // trivially. Every message in this schema has at least one scalar field, so a zero
            // here means Populate silently failed.
            populated.ShouldBeGreaterThan(0, $"{type.Name}: no fields were populated");
        }
    }

    private static int Populate(IMessage message, MessageDescriptor descriptor)
    {
        int count = 0;

        foreach (FieldDescriptor field in descriptor.Fields.InDeclarationOrder())
        {
            if (field.IsRepeated || field.IsMap)
            {
                continue;
            }

            object? value = field.FieldType switch
            {
                FieldType.UInt32 or FieldType.Fixed32 => 1234u,
                FieldType.Int32 or FieldType.SFixed32 or FieldType.SInt32 => 1234,
                FieldType.UInt64 or FieldType.Fixed64 => 9876543210UL,
                FieldType.Int64 or FieldType.SFixed64 or FieldType.SInt64 => 9876543210L,
                FieldType.Float => -2.5f,
                FieldType.Double => 1.25,
                FieldType.Bool => true,
                FieldType.String => "x",
                FieldType.Enum => 1,
                _ => null,
            };

            if (value is null)
            {
                continue;
            }

            field.Accessor.SetValue(message, value);
            count++;
        }

        return count;
    }
}
