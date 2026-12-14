namespace Sim.Core.Thermal;

/// <summary>
/// The result of advancing one home's thermal state by one step.
/// </summary>
/// <param name="IndoorC">Indoor temperature at the end of the step, °C.</param>
/// <param name="Mode">The thermostat mode to carry into the next step - the hysteresis memory.</param>
/// <param name="Hvac">What the equipment did, including its electrical draw.</param>
public readonly record struct HomeThermalResult(float IndoorC, HvacMode Mode, HvacOutput Hvac);

/// <summary>
/// One home, one step: schedule lookup, thermostat decision, equipment response, physics
/// integration.
/// <para>
/// This is <b>steps 3 and 5 of decision 0039's step order</b> for space conditioning - "local
/// controllers choose device power" and "integrate physics" - for a single home. It is deliberately
/// a pure function over explicit parameters rather than a method on engine state: the same call
/// serves the reference engine sweeping a region, a single-home test, and 1.14's event-driven
/// engine, and those must agree exactly or the equivalence tests PLAN requires cannot pass.
/// </para>
/// <para>
/// <b>Order within the step matters and is fixed here.</b> The thermostat decides from the
/// temperature at the <i>start</i> of the step, and the equipment runs for the whole step at the
/// output that decision implies. Deciding from the end-of-step temperature would need the physics
/// to run first, which is circular; re-deciding mid-step would make the result depend on a
/// sub-step the engine does not have. This is the same reasoning that fixes weather before control
/// in 0039.
/// </para>
/// </summary>
public static class HomeThermalStep
{
    /// <summary>
    /// Advances one home.
    /// </summary>
    /// <param name="archetype">The home's class, carrying envelope, equipment and schedule.</param>
    /// <param name="indoorC">Indoor temperature at the start of the step, °C.</param>
    /// <param name="mode">Thermostat mode carried from the previous step.</param>
    /// <param name="outdoorC">Outdoor temperature for this step, °C.</param>
    /// <param name="internalGainKw">
    /// Heat from occupants, lighting, appliances and solar, kW. Positive adds heat. 1.6 owns
    /// computing it; passed in so 1.3 does not have to invent occupant behaviour.
    /// </param>
    /// <param name="simTimeSeconds">Sim time at the start of the step (decision 0003).</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC, seconds. Spokane standard time is -28800.</param>
    /// <param name="stepSeconds">Step length, seconds.</param>
    /// <returns>The new indoor temperature, mode and equipment output.</returns>
    public static HomeThermalResult Step(
        HomeArchetype archetype,
        float indoorC,
        HvacMode mode,
        float outdoorC,
        float internalGainKw,
        long simTimeSeconds,
        int utcOffsetSeconds,
        double stepSeconds)
    {
        ArgumentNullException.ThrowIfNull(archetype);

        return Step(archetype, indoorC, mode, outdoorC, internalGainKw,
            archetype.Schedule.At(simTimeSeconds, utcOffsetSeconds), stepSeconds);
    }

    internal static HomeThermalResult Step(
        HomeArchetype archetype,
        float indoorC,
        HvacMode mode,
        float outdoorC,
        float internalGainKw,
        SetpointWindow setpoints,
        double stepSeconds)
    {
        HvacMode nextMode = Thermostat.Next(mode, indoorC, setpoints, archetype.DeadbandC);
        HvacOutput hvac = ChooseOutput(archetype, indoorC, nextMode, outdoorC, internalGainKw, setpoints);
        float nextIndoorC = ThermalModel.Step(indoorC, outdoorC, hvac.ThermalKw + internalGainKw,
            archetype.ResistanceCPerKw, archetype.CapacityKwhPerC, stepSeconds);
        return new HomeThermalResult(nextIndoorC, nextMode, hvac);
    }

    internal static HvacOutput ChooseOutput(HomeArchetype archetype, float indoorC, HvacMode nextMode,
        float outdoorC, float internalGainKw, SetpointWindow setpoints)
    {
        // What the HVAC would have to supply, on top of internal gains, to hold the setpoint it is
        // working towards. Subtracting the gains is the whole reason a well-occupied home needs
        // less heat than an empty one - and in summer it is why cooling demand exists at outdoor
        // temperatures below the cooling setpoint.
        double requiredThermalKw = 0.0;
        float droopC = 0.0f;
        if (nextMode != HvacMode.Off)
        {
            float target = nextMode == HvacMode.Heating ? setpoints.HeatingC : setpoints.CoolingC;
            requiredThermalKw =
                ThermalModel.HoldingHeatKw(target, outdoorC, archetype.ResistanceCPerKw)
                - internalGainKw;

            // Droop is how far the home is BEHIND its heating setpoint, which is what brings in a
            // second stage. Only meaningful for heating: a home above its cooling setpoint is
            // handled by the cooling branch, and air conditioners have no second stage here.
            if (nextMode == HvacMode.Heating)
            {
                droopC = target - indoorC;
            }
        }

        return archetype.Equipment.Run(nextMode, outdoorC, requiredThermalKw, droopC);
    }
}
