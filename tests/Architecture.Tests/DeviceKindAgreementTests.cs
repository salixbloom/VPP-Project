using Shouldly;
using Xunit;
using SimKind = Sim.Core.Cities.DeviceKind;
using WireKind = Contracts.V1.DeviceKind;

namespace Architecture.Tests;

/// <summary>
/// Keeps <c>Sim.Core.Cities.DeviceKind</c> and <c>Contracts.V1.DeviceKind</c> in agreement.
/// <para>
/// The two enums are deliberately separate: <c>Sim.Core</c> references nothing, which keeps
/// Google.Protobuf out of the hot path, and the direction matters - the model should drive the wire
/// format, so a proto renumbering must not be able to change engine semantics.
/// </para>
/// <para>
/// The cost of that choice is exactly this risk: two enums drifting quietly, so that a device kind
/// added to one is silently dropped when telemetry crosses the boundary. These tests are the
/// mitigation, and they live here because <c>Architecture.Tests</c> is the only project that
/// references both sides.
/// </para>
/// </summary>
[Trait("Category", "Architecture")]
public sealed class DeviceKindAgreementTests
{
    /// <summary>
    /// Every value must exist on both sides with the same number, so a cast across the boundary is
    /// lossless in both directions.
    /// </summary>
    [Fact]
    public void The_two_device_kind_enums_have_identical_names_and_values()
    {
        Dictionary<string, int> sim = Enum.GetValues<SimKind>()
            .ToDictionary(v => Normalize(v.ToString()), v => (int)v);

        Dictionary<string, int> wire = Enum.GetValues<WireKind>()
            .ToDictionary(v => Normalize(v.ToString()), v => (int)v);

        // Non-vacuity: a mistyped enum reference that resolved to an empty set would otherwise make
        // every assertion below pass trivially.
        sim.Count.ShouldBeGreaterThan(1, "Sim.Core.Cities.DeviceKind must have real values");
        wire.Count.ShouldBeGreaterThan(1, "Contracts.V1.DeviceKind must have real values");

        sim.Keys.Order().ShouldBe(
            wire.Keys.Order(),
            "the model and wire device kinds must name the same things");

        foreach ((string name, int value) in sim)
        {
            wire[name].ShouldBe(
                value,
                $"device kind '{name}' is {value} in Sim.Core but {wire[name]} on the wire; a cast " +
                "across the boundary would silently change the device type");
        }
    }

    /// <summary>
    /// Zero must mean "unspecified" on both sides. proto3 decodes an absent enum field to zero, so
    /// if zero meant a real device kind, a message that never set the field would arrive claiming to
    /// be that kind.
    /// </summary>
    [Fact]
    public void Zero_is_unspecified_on_both_sides()
    {
        ((int)SimKind.Unspecified).ShouldBe(0);
        ((int)WireKind.Unspecified).ShouldBe(0);
    }

    /// <summary>
    /// Protobuf C# generation prefixes enum members with the enum name stripped, so
    /// <c>DEVICE_KIND_EV_CHARGER</c> becomes <c>EvCharger</c>. Both sides therefore already use
    /// PascalCase; this normalisation exists so the comparison is about identity rather than
    /// casing, and would still hold if the generator's convention changed.
    /// </summary>
    private static string Normalize(string name) =>
        name.Replace("_", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
}
