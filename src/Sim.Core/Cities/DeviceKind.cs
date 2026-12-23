namespace Sim.Core.Cities;

/// <summary>
/// The behind-the-meter device types the simulation models (decision 0006's device level).
/// <para>
/// <b>Deliberately a separate enum from <c>Contracts.V1.DeviceKind</c>, not a reuse of it.</b>
/// <c>Sim.Core</c> references nothing - it is the hot path, and keeping it free of Google.Protobuf
/// is worth more than avoiding one duplicated enum. The deeper reason is direction: the model should
/// drive the wire format, so a proto renumbering must not be able to change engine semantics.
/// </para>
/// <para>
/// The numeric values match <c>Contracts.V1.DeviceKind</c>, and
/// <c>Architecture.Tests.DeviceKindAgreementTests</c> asserts they stay matched. Without that test
/// this would be two enums drifting quietly, which is strictly worse than the coupling it avoids.
/// </para>
/// </summary>
public enum DeviceKind
{
    /// <summary>Not set. Present because proto3 decodes an unset enum to zero.</summary>
    Unspecified = 0,

    /// <summary>Home battery. Charges (positive) and discharges (negative) per decision 0001.</summary>
    Battery = 1,

    /// <summary>EV charger. Draws only.</summary>
    EvCharger = 2,

    /// <summary>Rooftop solar PV. Exports only, so its power is negative or zero.</summary>
    SolarPv = 3,

    /// <summary>Heat pump for space conditioning.</summary>
    HeatPump = 4,

    /// <summary>Controllable electric water heater.</summary>
    WaterHeater = 5,

    /// <summary>
    /// The home's uncontrollable load - cooking, refrigeration, electronics. Every home has one, so
    /// it is not subject to an adoption rate. Includes lighting only where the home has no separate
    /// <see cref="Lighting"/> device.
    /// </summary>
    BaseLoad = 6,

    /// <summary>Household lights, following the time of day (decision 0080). Not controllable.</summary>
    Lighting = 7,
}
