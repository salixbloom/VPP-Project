namespace Sim.Core.Thermal;

/// <summary>
/// The deadband controller <c>PLAN.md</c> 1.3 asks for: decides whether a home is heating, cooling
/// or off, given where it is and what its schedule currently wants.
/// <para>
/// <b>Why a deadband and not a setpoint comparison.</b> With 1 s steps (decision 0004) a bare
/// comparison against the setpoint would switch the equipment on and off every few steps once the
/// home arrived - thousands of cycles an hour, which is both physically wrong and, for the VPP
/// side, catastrophic: report-by-exception (decision 0009) would emit a message on every one of
/// them. Hysteresis is therefore not a refinement, it is what makes the model and the telemetry
/// tractable. The band is the same mechanism a real thermostat uses.
/// </para>
/// <para>
/// The band is centred on the setpoint: heating starts at <c>heatingC - deadband/2</c> and stops at
/// <c>heatingC + deadband/2</c>. Centring rather than offsetting one side means the average held
/// temperature is the setpoint, which is what an occupant would expect and what 1.13's comparison
/// against real load shapes assumes.
/// </para>
/// <para>
/// This type is stateless on purpose - the mode is passed in and returned rather than held - so a
/// per-home array of modes can be swept in the parallel phase without any per-home object, which
/// is what decision 0006's struct-of-arrays layout needs.
/// </para>
/// </summary>
public static class Thermostat
{
    /// <summary>
    /// A conventional residential deadband, °C. About 1 °F either side of setpoint.
    /// </summary>
    public const float DefaultDeadbandC = 1.0f;

    /// <summary>
    /// Decides the mode for this step.
    /// </summary>
    /// <param name="current">The mode from the previous step; this is the hysteresis memory.</param>
    /// <param name="indoorC">Current indoor temperature, °C.</param>
    /// <param name="setpoints">The setpoints in force, from <see cref="ThermostatSchedule.At"/>.</param>
    /// <param name="deadbandC">Total band width in °C, split either side of setpoint. Must be positive.</param>
    /// <returns>The mode to run this step.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="deadbandC"/> is not positive.</exception>
    public static HvacMode Next(
        HvacMode current,
        float indoorC,
        SetpointWindow setpoints,
        float deadbandC = DefaultDeadbandC)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(deadbandC);

        float half = deadbandC / 2.0f;

        // Each mode has its own exit test, which is what hysteresis means: the temperature that
        // starts heating is not the temperature that stops it.
        switch (current)
        {
            case HvacMode.Heating:
                // Keep heating until the top of the band. Note it can hand straight over to
                // cooling if the schedule changed under it - a setpoint drop at the start of an
                // away window can leave a home above the new cooling setpoint.
                if (indoorC < setpoints.HeatingC + half)
                {
                    return HvacMode.Heating;
                }

                break;

            case HvacMode.Cooling:
                if (indoorC > setpoints.CoolingC - half)
                {
                    return HvacMode.Cooling;
                }

                break;

            case HvacMode.Off:
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(current), current, "Unknown HVAC mode.");
        }

        // Either we were off, or we just satisfied the band. Heating is tested first; the two can
        // never both be true, because ThermostatSchedule's constructor rejects a window whose
        // heating setpoint is at or above its cooling setpoint, and the bands can only overlap if
        // the deadband exceeds the gap between them - which StartsWithinDeadband guards.
        if (indoorC <= setpoints.HeatingC - half)
        {
            return HvacMode.Heating;
        }

        if (indoorC >= setpoints.CoolingC + half)
        {
            return HvacMode.Cooling;
        }

        return HvacMode.Off;
    }

    /// <summary>
    /// Whether a deadband is too wide for a schedule, which would let the heating and cooling
    /// bands overlap and make the home heat and cool alternately forever.
    /// <para>
    /// Exposed as a check rather than enforced inside <see cref="Next"/> because the deadband is a
    /// per-home equipment property and the schedule is a per-home behaviour property: they are
    /// validated together once when a home is set up, not on every step of every home.
    /// </para>
    /// </summary>
    /// <param name="schedule">The schedule to check.</param>
    /// <param name="deadbandC">Proposed band width, °C.</param>
    /// <returns><c>true</c> if every window keeps the two bands apart.</returns>
    public static bool IsDeadbandSafe(ThermostatSchedule schedule, float deadbandC)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        foreach (SetpointWindow window in schedule.Windows)
        {
            // The bands are [heat - d/2, heat + d/2] and [cool - d/2, cool + d/2]. They stay
            // disjoint exactly when the setpoints differ by more than the full deadband.
            if (window.CoolingC - window.HeatingC <= deadbandC)
            {
                return false;
            }
        }

        return true;
    }
}
