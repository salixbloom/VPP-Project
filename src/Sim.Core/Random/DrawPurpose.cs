namespace Sim.Core.Random;

/// <summary>
/// The "stream/event type" coordinate from decision 0008 - what a draw is <i>for</i>.
/// <para>
/// Separating purposes is what makes the generator safe to extend. Two different uses at the same
/// home and the same instant must not share a value, and a new device type added later must not
/// perturb the draws of an existing one - decision 0008 calls that out specifically, because
/// otherwise adding a device invalidates every stored golden file.
/// </para>
/// <para>
/// <b>Values are a contract.</b> A purpose number is part of the coordinate tuple, so changing
/// one changes every value that purpose ever produced. Append new members; never renumber or reorder.
/// The same rule as <c>HomeArchetype.All</c>'s ordering, and for the same reason.
/// </para>
/// </summary>
public enum DrawPurpose
{
    /// <summary>
    /// Not set. Present so a defaulted field is obviously wrong rather than silently taking
    /// another purpose's values.
    /// </summary>
    Unspecified = 0,

    /// <summary>Multiplicative noise on a home's non-flexible appliance load (1.4).</summary>
    BaseLoadNoise = 1,

    /// <summary>Per-home variation of thermal parameters within an archetype (1.3).</summary>
    ThermalVariation = 2,

    /// <summary>Occupant arrival, departure and activity events (1.6).</summary>
    OccupantEvent = 3,

    /// <summary>Hot-water draw timing and volume (1.6).</summary>
    WaterDraw = 4,

    /// <summary>Vehicle arrival, departure and energy need (1.6).</summary>
    VehicleSession = 5,

    /// <summary>Message loss, delay and device dropout (1.10).</summary>
    CommsFault = 6,

    /// <summary>Device-level quirks: setpoint offsets, efficiency scatter (1.3, 1.4).</summary>
    DeviceQuirk = 7,

    /// <summary>How early or late a home's lighting day runs (decision 0080).</summary>
    LightingShift = 8,

    /// <summary>Where the clouds are. The home coordinate carries a cloud column instead (decision 0082).</summary>
    CloudField = 9,

    /// <summary>A water heater's setting, heat loss and starting temperature (decision 0097).</summary>
    WaterHeater = 10,
}
