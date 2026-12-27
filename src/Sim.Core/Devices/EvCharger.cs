namespace Sim.Core.Devices;

/// <summary>
/// An EV charger's fixed parameters - the "charger level" half of <c>PLAN.md</c> 1.4's EV item.
/// </summary>
/// <param name="MaxPowerKw">
/// Rated charge power, kW. Level 1 is about 1.4 kW, level 2 between 7 and 11 kW. The difference
/// matters more than it looks: a level 1 charger has almost no flexibility to offer because it needs
/// every hour it is plugged in, while a level 2 charger can meet the same need in a third of the
/// time and donate the rest.
/// </param>
/// <param name="ChargeEfficiency">
/// Fraction of metered energy that reaches the battery, in <c>(0, 1]</c>. Onboard-charger and
/// cable losses, typically 0.88-0.92.
/// </param>
public sealed record EvChargerSpec(float MaxPowerKw, float ChargeEfficiency)
{
    /// <summary>A common level 2 home charger: 7.4 kW, 90% efficient.</summary>
    public static EvChargerSpec Level2 { get; } = new(7.4f, 0.90f);

    /// <summary>A level 1 cord plugged into a normal outlet: 1.4 kW.</summary>
    public static EvChargerSpec Level1 { get; } = new(1.4f, 0.88f);

    /// <summary>Throws if any parameter is outside its physical range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is invalid.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPowerKw);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ChargeEfficiency);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ChargeEfficiency, 1.0f);
    }
}

/// <summary>
/// A vehicle's session: when it is present and what it needs - <c>PLAN.md</c> 1.4's "arrival/
/// departure times, energy needed, plugged-in state, departure deadline".
/// <para>
/// <b>Arrival and departure are inputs, not a model.</b> <c>PLAN.md</c> 1.6 owns occupant
/// behaviour, which is what decides when a car comes home. This type is the interface between the
/// two, so 1.4 can model charging without inventing commute patterns - the same split used for
/// weather in 1.3.
/// </para>
/// </summary>
/// <param name="ArrivalSecond">Sim time the vehicle plugs in.</param>
/// <param name="DepartureSecond">
/// Sim time it leaves. The deadline: energy not delivered by now is energy the driver does not
/// have, which is the constraint a VPP must respect to stay welcome.
/// </param>
/// <param name="EnergyNeededKwh">Energy the battery needs by departure, kWh at the battery.</param>
public readonly record struct EvSession(
    long ArrivalSecond, long DepartureSecond, double EnergyNeededKwh)
{
    /// <summary>Whether the vehicle is plugged in at a given sim time.</summary>
    /// <param name="simTimeSeconds">Sim time to test.</param>
    /// <returns><c>true</c> if plugged in.</returns>
    public bool IsPluggedIn(long simTimeSeconds) =>
        simTimeSeconds >= ArrivalSecond && simTimeSeconds < DepartureSecond;

    /// <summary>Seconds remaining until departure, never negative.</summary>
    /// <param name="simTimeSeconds">Sim time to measure from.</param>
    /// <returns>Seconds until departure.</returns>
    public double SecondsUntilDeparture(long simTimeSeconds) =>
        Math.Max(0.0, DepartureSecond - simTimeSeconds);
}

/// <summary>
/// What a charger did over one step.
/// </summary>
/// <param name="PowerKw">Metered power, kW, positive or zero: an EV charger only ever draws.</param>
/// <param name="DeliveredKwh">Energy delivered to the vehicle battery this step, kWh.</param>
/// <param name="RemainingNeedKwh">Energy still needed after this step, kWh.</param>
public readonly record struct EvChargeResult(
    float PowerKw, double DeliveredKwh, double RemainingNeedKwh);

/// <summary>
/// EV charging.
/// <para>
/// <b>The flexibility a VPP can take is the slack between "enough time" and "only just enough
/// time", and that is why <see cref="MinimumPowerToMeetDeadlineKw"/> exists as a public question.</b>
/// A vehicle that needs 30 kWh with eight hours on a 7.4 kW charger can be paused for four of them
/// and still leave full; the same vehicle with four hours left cannot be paused at all. Phase 3
/// must be able to ask which case it is <i>before</i> curtailing, rather than discovering
/// afterwards that a driver was left short - and <c>PLAN.md</c> 1.4's fourth EV test is exactly
/// that scenario.
/// </para>
/// </summary>
public static class EvCharger
{
    /// <summary>
    /// Charges for one step.
    /// </summary>
    /// <param name="spec">The charger's parameters.</param>
    /// <param name="session">The vehicle's session.</param>
    /// <param name="remainingNeedKwh">Energy still needed, kWh at the battery.</param>
    /// <param name="simTimeSeconds">Sim time at the start of the step.</param>
    /// <param name="stepSeconds">Step length, seconds.</param>
    /// <param name="allowedPowerKw">
    /// Ceiling imposed from outside - a VPP curtailment, or the charger's own schedule. Defaults to
    /// no limit beyond the rating. Pass zero to pause.
    /// </param>
    /// <returns>Metered power, energy delivered, and the need that remains.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="spec"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="stepSeconds"/> is not positive.</exception>
    public static EvChargeResult Step(
        EvChargerSpec spec,
        EvSession session,
        double remainingNeedKwh,
        long simTimeSeconds,
        double stepSeconds,
        float allowedPowerKw = float.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);

        double need = Math.Max(0.0, remainingNeedKwh);

        // Not plugged in means no power, whatever anyone asks for. PLAN.md 1.4 makes this a
        // property test of its own, and it is the one rule a dispatch must never be able to break.
        if (!session.IsPluggedIn(simTimeSeconds) || need <= 0.0 || allowedPowerKw <= 0.0f)
        {
            return new EvChargeResult(0.0f, 0.0, need);
        }

        double hours = stepSeconds / Units.SecondsPerHour;

        float powerKw = Math.Min(spec.MaxPowerKw, allowedPowerKw);

        // Never draw more than the vehicle can still absorb. Expressed at the meter, because the
        // need is at the battery and the losses are on the way in.
        double meteredNeedKwh = need / spec.ChargeEfficiency;
        powerKw = (float)Math.Min(powerKw, meteredNeedKwh / hours);

        double deliveredKwh = powerKw * hours * spec.ChargeEfficiency;

        // Clamp against float drift so the need can reach exactly zero rather than a residue that
        // keeps the charger awake for one more step.
        deliveredKwh = Math.Min(deliveredKwh, need);

        return new EvChargeResult(powerKw, deliveredKwh, need - deliveredKwh);
    }

    /// <summary>
    /// The lowest constant power that still meets the deadline - the dividing line between a
    /// vehicle a VPP may curtail and one it may not.
    /// </summary>
    /// <param name="spec">The charger's parameters.</param>
    /// <param name="session">The vehicle's session.</param>
    /// <param name="remainingNeedKwh">Energy still needed, kWh at the battery.</param>
    /// <param name="simTimeSeconds">Sim time to measure from.</param>
    /// <returns>
    /// Required metered power in kW. Zero when nothing is needed. <see cref="float.PositiveInfinity"/>
    /// when the deadline has passed with energy still owed, which says "no amount of power fixes
    /// this" rather than silently returning a large finite number.
    /// </returns>
    public static float MinimumPowerToMeetDeadlineKw(
        EvChargerSpec spec, EvSession session, double remainingNeedKwh, long simTimeSeconds)
    {
        ArgumentNullException.ThrowIfNull(spec);

        double need = Math.Max(0.0, remainingNeedKwh);
        if (need <= 0.0)
        {
            return 0.0f;
        }

        double secondsLeft = session.SecondsUntilDeparture(simTimeSeconds);
        if (secondsLeft <= 0.0)
        {
            return float.PositiveInfinity;
        }

        double meteredKwh = need / spec.ChargeEfficiency;
        return (float)(meteredKwh / (secondsLeft / Units.SecondsPerHour));
    }

    /// <summary>
    /// Whether the deadline can still be met at full rated power - that is, whether there is any
    /// slack at all.
    /// </summary>
    /// <param name="spec">The charger's parameters.</param>
    /// <param name="session">The vehicle's session.</param>
    /// <param name="remainingNeedKwh">Energy still needed, kWh at the battery.</param>
    /// <param name="simTimeSeconds">Sim time to measure from.</param>
    /// <returns><c>true</c> if the rated power is enough.</returns>
    public static bool CanStillMeetDeadline(
        EvChargerSpec spec, EvSession session, double remainingNeedKwh, long simTimeSeconds)
    {
        ArgumentNullException.ThrowIfNull(spec);

        float required = MinimumPowerToMeetDeadlineKw(
            spec, session, remainingNeedKwh, simTimeSeconds);

        // A small tolerance, because "exactly enough" fails on float rounding otherwise and a
        // vehicle that needs precisely its rated power for precisely the time remaining is a case
        // the deadline tests construct deliberately.
        return required <= spec.MaxPowerKw * (1.0f + 1e-5f);
    }
}
