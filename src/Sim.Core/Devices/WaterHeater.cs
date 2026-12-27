namespace Sim.Core.Devices;

/// <summary>
/// How a water heater makes heat.
/// </summary>
public enum WaterHeaterKind
{
    /// <summary>Resistance elements. COP 1, cheap to buy, the heaviest load.</summary>
    Resistance = 0,

    /// <summary>
    /// Heat-pump water heater. Two to four times as efficient, but far slower to recover, which is
    /// what makes it both attractive and awkward to a VPP: less energy to shift, and less headroom
    /// to shift it in.
    /// </summary>
    HeatPump = 1,
}

/// <summary>
/// A water heater's fixed parameters - <c>PLAN.md</c> 1.4's "tank temperature, draw schedule,
/// resistance or heat-pump water heater".
/// </summary>
/// <param name="Kind">What makes the heat.</param>
/// <param name="TankLitres">Tank volume, litres. 190 L (50 gal) is the common residential size.</param>
/// <param name="SetpointC">
/// Target temperature, °C. 49 °C (120 °F) is the factory setting. The engines give each home its own (decision 0097).
/// </param>
/// <param name="DeadbandC">
/// How far the tank may fall below setpoint before the element fires, °C. Wider than a thermostat's
/// because a tank is stratified and a few degrees at the sensor is normal.
/// </param>
/// <param name="ElementKw">Heat output when running, kW thermal.</param>
/// <param name="Cop">
/// Coefficient of performance: heat delivered per unit of electricity. 1.0 for resistance, 2.5-3.5
/// for a heat pump.
/// </param>
/// <param name="StandbyLossWPerK">
/// Standing heat loss to the room per degree of difference, W/K. This is the term that makes a tank
/// a thermal battery with a leak, and it is why pre-heating is not free.
/// </param>
/// <param name="MaxSafeC">
/// Upper safety limit, °C. A real tank has a thermal cut-out, which usually opens at 170 °F (76.7 °C). Modelling it
/// means a runaway shows up as a clamped temperature rather than as boiling water.
/// </param>
public sealed record WaterHeaterSpec(
    WaterHeaterKind Kind,
    float TankLitres,
    float SetpointC,
    float DeadbandC,
    float ElementKw,
    float Cop,
    float StandbyLossWPerK,
    float MaxSafeC)
{
    /// <summary>
    /// Specific heat of water, kWh per litre per °C. 4.186 kJ/(kg·K) converted, with 1 L = 1 kg.
    /// <para>
    /// Written as a derived constant rather than a magic number because every energy figure in this
    /// file depends on it, and the conservation test checks against the same value - so if it were
    /// wrong, the test would agree with the bug.
    /// </para>
    /// </summary>
    public const double SpecificHeatKwhPerLitrePerC = 4.186 / 3600.0;

    /// <summary>Thermal capacitance of a full tank, kWh/°C.</summary>
    public double TankCapacityKwhPerC => TankLitres * SpecificHeatKwhPerLitrePerC;

    /// <summary>Electrical draw while heating, kW.</summary>
    public float ElectricalKw => ElementKw / Cop;

    /// <summary>A standard 190 L resistance tank with 4.5 kW elements.</summary>
    public static WaterHeaterSpec Resistance { get; } = new(
        WaterHeaterKind.Resistance,
        TankLitres: 190.0f,
        SetpointC: 49.0f,
        DeadbandC: 5.0f,
        ElementKw: 4.5f,
        Cop: 1.0f,
        StandbyLossWPerK: 1.6f,
        MaxSafeC: 76.7f);

    /// <summary>
    /// A 270 L heat-pump unit. Larger tank and a smaller element, which is how the slower recovery
    /// is made tolerable - the storage compensates for the power.
    /// </summary>
    public static WaterHeaterSpec HeatPump { get; } = new(
        WaterHeaterKind.HeatPump,
        TankLitres: 270.0f,
        SetpointC: 49.0f,
        DeadbandC: 5.0f,
        ElementKw: 1.4f,
        Cop: 3.0f,
        StandbyLossWPerK: 1.2f,
        MaxSafeC: 76.7f);

    /// <summary>Throws if any parameter is outside its physical range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is invalid.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(TankLitres);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ElementKw);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Cop);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(DeadbandC);
        ArgumentOutOfRangeException.ThrowIfNegative(StandbyLossWPerK);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxSafeC, SetpointC);
    }
}

/// <summary>
/// What a water heater did over one step.
/// </summary>
/// <param name="TankC">Tank temperature at the end of the step, °C.</param>
/// <param name="PowerKw">Metered electrical power, kW, positive or zero.</param>
/// <param name="HeatAddedKwh">Heat put into the water by the element, kWh.</param>
/// <param name="HeatDrawnKwh">Heat removed by hot-water draw, kWh.</param>
/// <param name="StandbyLossKwh">Heat lost to the surrounding room, kWh.</param>
/// <param name="Heating">Whether the element ran.</param>
public readonly record struct WaterHeaterResult(
    float TankC,
    float PowerKw,
    double HeatAddedKwh,
    double HeatDrawnKwh,
    double StandbyLossKwh,
    bool Heating);

/// <summary>
/// Water-heater physics: a stirred tank with an element, a draw and a standing loss.
/// <para>
/// <b>One well-mixed node, deliberately.</b> A real tank stratifies, and a stratified model would
/// predict the end of a long shower better. It would also need several nodes per tank, which at a
/// million homes is several million extra state values, and it would need a draw profile with
/// flow rates rather than energy - which 1.6 does not provide. The single node is honest about what
/// it can answer: energy over minutes and hours, which is what a VPP dispatches on. It will
/// understate the "ran out of hot water" moment, and that is recorded rather than hidden.
/// </para>
/// <para>
/// <b>Draws arrive as energy, not litres.</b> Converting a litre draw needs the incoming mains
/// temperature, which is weather-dependent and belongs to 1.8; taking energy keeps that decision
/// where it belongs and makes the conservation test exact.
/// </para>
/// </summary>
public static class WaterHeater
{
    /// <summary>
    /// Advances a tank by one step.
    /// </summary>
    /// <param name="spec">The heater's parameters.</param>
    /// <param name="tankC">Tank temperature at the start of the step, °C.</param>
    /// <param name="heating">Whether the element was running - the deadband's hysteresis memory.</param>
    /// <param name="ambientC">Temperature of the room the tank stands in, °C.</param>
    /// <param name="drawKwh">
    /// Heat removed by hot-water use this step, kWh. 1.6 owns the draw schedule; zero means no use.
    /// </param>
    /// <param name="stepSeconds">Step length, seconds.</param>
    /// <param name="allowHeating">
    /// Whether the element is permitted to run. A VPP curtailment, which for a water heater is the
    /// cheapest flexibility there is: the tank coasts on stored heat and the occupant may never
    /// notice.
    /// </param>
    /// <returns>The new tank temperature and the energy flows that produced it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="spec"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="stepSeconds"/> is not positive, or <paramref name="drawKwh"/> is negative.
    /// </exception>
    public static WaterHeaterResult Step(
        WaterHeaterSpec spec,
        float tankC,
        bool heating,
        float ambientC,
        double drawKwh,
        double stepSeconds,
        bool allowHeating = true)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);
        ArgumentOutOfRangeException.ThrowIfNegative(drawKwh);

        double hours = stepSeconds / Units.SecondsPerHour;
        double capacity = spec.TankCapacityKwhPerC;

        // Deadband hysteresis, the same shape as the thermostat in 1.3: the element fires at
        // setpoint minus deadband and runs until setpoint, so a tank cycles rather than chattering.
        bool nextHeating = heating
            ? tankC < spec.SetpointC
            : tankC <= spec.SetpointC - spec.DeadbandC;

        // The safety cut-out wins over everything, including a stuck deadband.
        if (tankC >= spec.MaxSafeC)
        {
            nextHeating = false;
        }

        if (!allowHeating)
        {
            nextHeating = false;
        }

        double heatAddedKwh = nextHeating ? spec.ElementKw * hours : 0.0;

        // Standby loss is proportional to the gap to the room, in W/K, so it is converted to kW.
        // Computed from the temperature at the START of the step, consistent with the engine's
        // rule that control and inputs are fixed across a step (decision 0039).
        double standbyLossKwh = spec.StandbyLossWPerK / 1000.0 * (tankC - ambientC) * hours;

        double netKwh = heatAddedKwh - drawKwh - standbyLossKwh;
        double nextTankC = tankC + (netKwh / capacity);

        // Clamp at the safety limit. Recorded as a real clamp rather than left to run away: an
        // element stuck on must show as a tank pinned at its cut-out, which is what the safe-limits
        // property test asserts.
        if (nextTankC > spec.MaxSafeC)
        {
            nextTankC = spec.MaxSafeC;
        }

        float electricalKw = nextHeating ? spec.ElectricalKw : 0.0f;

        return new WaterHeaterResult(
            (float)nextTankC,
            electricalKw,
            heatAddedKwh,
            drawKwh,
            standbyLossKwh,
            nextHeating);
    }

    /// <summary>
    /// How long a tank takes to recover from a given temperature to setpoint with no draw, at full
    /// element power.
    /// <para>
    /// Exposed because <c>PLAN.md</c> 1.4's unit test is about recovery time "for its element
    /// size", and because the expected time is the honest reference to compare a simulated recovery
    /// against - deriving it from the element and the tank rather than hard-coding a number is what
    /// makes that test meaningful when either changes.
    /// </para>
    /// </summary>
    /// <param name="spec">The heater's parameters.</param>
    /// <param name="fromC">Starting temperature, °C.</param>
    /// <returns>
    /// Recovery time in seconds, ignoring standby loss - so a lower bound, and the simulated time
    /// must be slightly longer.
    /// </returns>
    public static double IdealRecoverySeconds(WaterHeaterSpec spec, float fromC)
    {
        ArgumentNullException.ThrowIfNull(spec);

        if (fromC >= spec.SetpointC)
        {
            return 0.0;
        }

        double energyNeededKwh = (spec.SetpointC - fromC) * spec.TankCapacityKwhPerC;
        return energyNeededKwh / spec.ElementKw * Units.SecondsPerHour;
    }
}
