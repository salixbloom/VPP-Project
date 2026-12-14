namespace Sim.Core.Thermal;

/// <summary>
/// The one-resistance, one-capacitance (1R1C) thermal model of a single home, integrated with the
/// <b>exact exponential update</b> that <c>PLAN.md</c> 1.3 requires.
/// <para>
/// The home is one lumped mass at <c>indoorC</c> losing heat to outdoors through one resistance:
/// </para>
/// <code>
/// dT/dt = (outdoorC - T) / (R * C)  +  netHeatKw / C
/// </code>
/// <para>
/// With <c>outdoorC</c> and <c>netHeatKw</c> held constant across the step - which is exactly the
/// contract the engine's step order gives it, since weather is sampled once per tick (step 1) and
/// device power is chosen before physics runs (steps 3-5, decision
/// [0039]) - this has a closed-form
/// solution, and that is what <see cref="Step"/> evaluates:
/// </para>
/// <code>
/// steadyC = outdoorC + netHeatKw * R        // where the home settles if nothing changes
/// T(t+dt) = steadyC + (T(t) - steadyC) * exp(-dt / (R * C))
/// </code>
/// <para>
/// <b>Why exact rather than Euler.</b> A forward-Euler step is only conditionally stable: it needs
/// <c>dt &lt; R*C</c> and oscillates or diverges above it. A well-insulated home has a time
/// constant of hours, so 1 s steps would be fine - but 1.12's scenario runner and 1.14's
/// event-driven engine are both free to take much longer steps, and an integrator that silently
/// becomes wrong at large <c>dt</c> would make those engines disagree with this one for reasons
/// that have nothing to do with their logic. The exponential form is unconditionally stable and
/// exact for any step size, so step size becomes a performance choice rather than a correctness
/// one. It costs one <c>Math.Exp</c> per home per step; 1.15 owns deciding whether that needs
/// caching.
/// </para>
/// <para>
/// <b>Units</b> follow decision 0002 throughout: <c>R</c> in °C/kW, <c>C</c> in kWh/°C, heat in kW,
/// temperatures in °C. Those make the time constant <c>R*C</c> come out in <b>hours</b>
/// (°C/kW × kWh/°C = kWh/kW = h), which is why the step length is converted from seconds here
/// rather than at the call site - a units slip in that conversion is the single easiest way to get
/// a plausible-looking but wrong trajectory, and decision 0002 accepted that there is no
/// compile-time protection against it.
/// </para>
/// <para>
/// Arithmetic is in <c>double</c> and the result is returned as <c>float</c>: decision 0007 keeps
/// per-home state in <c>float</c>, but doing the exponential in single precision would lose
/// accuracy the analytical tests are built to detect.
/// </para>
/// </summary>
public static class ThermalModel
{
    /// <summary>Seconds per hour, since <c>R*C</c> is in hours and step lengths are in seconds.</summary>
    private const double SecondsPerHour = 3600.0;

    /// <summary>
    /// Advances a home's indoor temperature by one step using the exact exponential solution.
    /// </summary>
    /// <param name="indoorC">Current indoor temperature, °C.</param>
    /// <param name="outdoorC">Outdoor temperature, °C, held constant across the step.</param>
    /// <param name="netHeatKw">
    /// Net heat into the home in kW, held constant across the step: positive heats, negative cools.
    /// This is HVAC output plus internal gains, <b>not</b> electrical draw - a heat pump delivering
    /// 9 kW of heat while drawing 3 kW passes 9 here, which is what its COP means.
    /// </param>
    /// <param name="resistanceCPerKw">Thermal resistance R, °C/kW. Must be positive.</param>
    /// <param name="capacityKwhPerC">Thermal capacitance C, kWh/°C. Must be positive.</param>
    /// <param name="stepSeconds">Step length in seconds. Must be positive.</param>
    /// <returns>Indoor temperature at the end of the step, °C.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="resistanceCPerKw"/>, <paramref name="capacityKwhPerC"/> or
    /// <paramref name="stepSeconds"/> is not positive.
    /// </exception>
    public static float Step(
        float indoorC,
        float outdoorC,
        float netHeatKw,
        float resistanceCPerKw,
        float capacityKwhPerC,
        double stepSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resistanceCPerKw);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityKwhPerC);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);

        double steady = SteadyStateC(outdoorC, netHeatKw, resistanceCPerKw);
        double decay = DecayFactor(resistanceCPerKw, capacityKwhPerC, stepSeconds);

        // Written as steady + (T - steady) * decay rather than the algebraically equal
        // T * decay + steady * (1 - decay): the two differ in floating point, and this form is the
        // one that is exactly steady when T already equals steady, which is the behaviour the
        // no-overshoot property test asserts.
        return AdvanceWithConstantInputs(indoorC, steady, decay);
    }

    internal static float AdvanceWithConstantInputs(float indoorC, double steady, double decay) =>
        (float)(steady + ((indoorC - steady) * decay));

    /// <summary>
    /// The temperature the home settles at under constant conditions: <c>outdoorC + Q·R</c>.
    /// <para>
    /// Exposed because it is the quantity <c>PLAN.md</c> 1.3's first analytical test names, and
    /// because the thermostat needs to know whether a setpoint is even reachable with the
    /// equipment a home has - a heat pump that cannot lift the home to its setpoint in the current
    /// weather is the condition backup heat exists for, and asking this is how 1.3 detects it
    /// rather than waiting to observe a stall.
    /// </para>
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="netHeatKw">Net heat into the home, kW.</param>
    /// <param name="resistanceCPerKw">Thermal resistance R, °C/kW.</param>
    /// <returns>Steady-state indoor temperature, °C.</returns>
    public static double SteadyStateC(double outdoorC, double netHeatKw, double resistanceCPerKw) =>
        outdoorC + (netHeatKw * resistanceCPerKw);

    /// <summary>
    /// The fraction of the gap to steady state that <b>remains</b> after one step,
    /// <c>exp(-dt / (R·C))</c>: 1 means nothing moved, 0 means the home reached steady state.
    /// </summary>
    /// <param name="resistanceCPerKw">Thermal resistance R, °C/kW.</param>
    /// <param name="capacityKwhPerC">Thermal capacitance C, kWh/°C.</param>
    /// <param name="stepSeconds">Step length in seconds.</param>
    /// <returns>A value in (0, 1].</returns>
    public static double DecayFactor(
        double resistanceCPerKw,
        double capacityKwhPerC,
        double stepSeconds)
    {
        double timeConstantHours = resistanceCPerKw * capacityKwhPerC;
        return Math.Exp(-(stepSeconds / SecondsPerHour) / timeConstantHours);
    }

    /// <summary>
    /// The net heat in kW needed to hold the home exactly at <paramref name="targetC"/> under
    /// constant conditions - the inverse of <see cref="SteadyStateC"/>.
    /// <para>
    /// This is the home's instantaneous thermal demand, and it is what the HVAC controller sizes
    /// its output against. Positive means heat must be added.
    /// </para>
    /// </summary>
    /// <param name="targetC">Temperature to hold, °C.</param>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="resistanceCPerKw">Thermal resistance R, °C/kW. Must be positive.</param>
    /// <returns>Required net heat, kW.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="resistanceCPerKw"/> is not positive.</exception>
    public static double HoldingHeatKw(double targetC, double outdoorC, double resistanceCPerKw)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resistanceCPerKw);

        return (targetC - outdoorC) / resistanceCPerKw;
    }
}
