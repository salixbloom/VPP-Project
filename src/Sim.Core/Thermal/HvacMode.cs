namespace Sim.Core.Thermal;

/// <summary>
/// What the thermostat is currently calling for.
/// <para>
/// This is the thermostat's <b>state</b>, not just its output, because a deadband is hysteresis and
/// hysteresis needs memory: whether a home at 20.5 °C is heating depends on whether it was heating
/// a moment ago. So a per-home array of these is part of the engine's state, alongside indoor
/// temperature.
/// </para>
/// <para>
/// Left at the default <c>int</c> backing type. A <c>byte</c> would quarter the per-home array -
/// 1 MB rather than 4 MB at the million-home target - but that is an optimisation nobody has
/// measured, and the array can be narrowed independently of this enum if 1.15 finds it matters.
/// Picking <c>byte</c> here on an unmeasured hunch would also mean suppressing CA1028, which is
/// not worth it for a guess.
/// </para>
/// </summary>
public enum HvacMode
{
    /// <summary>Neither heating nor cooling. The home drifts towards outdoor temperature.</summary>
    Off = 0,

    /// <summary>Calling for heat.</summary>
    Heating = 1,

    /// <summary>Calling for cooling.</summary>
    Cooling = 2,
}
