namespace Sim.Core.Devices;

/// <summary>
/// A home battery's fixed parameters - <c>PLAN.md</c> 1.4's "state of charge, charge/discharge
/// power limits, round-trip efficiency, reserve floor".
/// <para>
/// Per installation rather than per home, like <see cref="Thermal.HvacEquipment"/>: a handful of
/// distinct products across a million homes, so the parameters are shared and only state of charge
/// is per home.
/// </para>
/// </summary>
/// <param name="CapacityKwh">Usable nameplate energy, kWh.</param>
/// <param name="MaxChargeKw">Rated charge power, kW, positive.</param>
/// <param name="MaxDischargeKw">Rated discharge power as a positive magnitude, kW.</param>
/// <param name="ChargeEfficiency">
/// Fraction of metered energy that reaches storage when charging, in <c>(0, 1]</c>.
/// </param>
/// <param name="DischargeEfficiency">
/// Fraction of stored energy that reaches the meter when discharging, in <c>(0, 1]</c>.
/// <para>
/// Round-trip efficiency is the product of the two. <c>PLAN.md</c> 1.4's conservation test fixes
/// this convention exactly - "energy in × charge efficiency − energy out ÷ discharge efficiency =
/// change in stored energy" - so losses are charged on the way in <i>and</i> on the way out rather
/// than being applied once. Splitting a 90% round trip as 0.95/0.9474 and applying it once as 0.9
/// give the same round trip but different intermediate states of charge, and the intermediate state
/// is what a dispatch decision reads.
/// </para>
/// </param>
/// <param name="ReserveFloorFraction">
/// Fraction of capacity held back, in <c>[0, 1)</c>. Real installations reserve 20-30% for outage
/// backup even in self-consumption mode.
/// </param>
public sealed record BatterySpec(
    double CapacityKwh,
    float MaxChargeKw,
    float MaxDischargeKw,
    float ChargeEfficiency,
    float DischargeEfficiency,
    float ReserveFloorFraction)
{
    /// <summary>The floor in kWh, below which discharge stops.</summary>
    public double ReserveFloorKwh => CapacityKwh * ReserveFloorFraction;

    /// <summary>Energy available to discharge from a given state of charge, kWh at the battery.</summary>
    /// <param name="storedKwh">Current stored energy, kWh.</param>
    /// <returns>Energy above the reserve floor, never negative.</returns>
    public double AvailableAboveReserveKwh(double storedKwh) =>
        Math.Max(0.0, storedKwh - ReserveFloorKwh);

    /// <summary>Round-trip efficiency, for reporting and sanity checks.</summary>
    public float RoundTripEfficiency => ChargeEfficiency * DischargeEfficiency;

    /// <summary>
    /// A typical installed residential battery: 13.5 kWh, 5 kW, ~90% round trip, 20% reserve.
    /// Figures are conventions in the range of current products, not a measurement of one.
    /// </summary>
    public static BatterySpec Typical { get; } = new(
        CapacityKwh: 13.5,
        MaxChargeKw: 5.0f,
        MaxDischargeKw: 5.0f,
        ChargeEfficiency: 0.95f,
        DischargeEfficiency: 0.95f,
        ReserveFloorFraction: 0.20f);

    /// <summary>Throws if any parameter is outside its physical range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is invalid.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(CapacityKwh);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxChargeKw);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxDischargeKw);

        // Efficiencies must be in (0, 1]. Zero would make the energy arithmetic divide by zero on
        // discharge; above one would create energy, which no later test would necessarily catch
        // because conservation is checked against these same numbers.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ChargeEfficiency);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ChargeEfficiency, 1.0f);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(DischargeEfficiency);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DischargeEfficiency, 1.0f);

        ArgumentOutOfRangeException.ThrowIfNegative(ReserveFloorFraction);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ReserveFloorFraction, 1.0f);
    }
}

/// <summary>
/// What a battery did over one step.
/// </summary>
/// <param name="PowerKw">
/// Metered power, kW: <b>positive charging</b> (drawing from the home), <b>negative discharging</b>
/// (supplying it), per decision 0001.
/// </param>
/// <param name="StoredKwh">Stored energy at the end of the step, kWh.</param>
/// <param name="CurtailedKw">
/// How much of the request could not be met, kW as a positive magnitude. Reported rather than
/// discarded because a VPP that is told "yes" and silently given less has no way to close the loop -
/// Phase 3's settlement depends on knowing what was actually delivered.
/// </param>
public readonly record struct BatteryResult(float PowerKw, double StoredKwh, float CurtailedKw);

/// <summary>
/// Battery physics: turns a request into metered power and a new state of charge, within the
/// device's limits.
/// <para>
/// <b>The clamping order is the whole design, and it is deliberate.</b> A request is clamped by
/// rated power first, then by the energy actually available in this step, and only then converted
/// through efficiency. Doing it in any other order lets a battery exceed a rated limit or step past
/// its reserve floor for one step before correcting, and a one-step violation is exactly what
/// <c>PLAN.md</c> 1.4's two bounding property tests exist to forbid.
/// </para>
/// <para>
/// Stateless, like <see cref="Thermal.HomeThermalStep"/>: state of charge is passed in and returned
/// so a per-home array can be swept in the parallel phase with no per-home object.
/// </para>
/// </summary>
public static class Battery
{
    /// <summary>
    /// Advances a battery by one step.
    /// </summary>
    /// <param name="spec">The battery's parameters.</param>
    /// <param name="storedKwh">Stored energy at the start of the step, kWh.</param>
    /// <param name="mode">What the battery is trying to do.</param>
    /// <param name="homeNetKwBeforeBattery">
    /// The home's net load excluding this battery, kW: positive importing, negative exporting.
    /// Used by <see cref="BatteryMode.SelfConsumption"/>, which is defined in terms of it.
    /// </param>
    /// <param name="dispatchKw">
    /// The VPP's commanded power, kW, same sign convention as the result. Used only in
    /// <see cref="BatteryMode.VppDispatch"/>.
    /// </param>
    /// <param name="stepSeconds">Step length, seconds.</param>
    /// <returns>Metered power, the new state of charge, and any curtailment.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="spec"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="stepSeconds"/> is not positive, or <paramref name="mode"/> is unknown.
    /// </exception>
    public static BatteryResult Step(
        BatterySpec spec,
        double storedKwh,
        BatteryMode mode,
        float homeNetKwBeforeBattery,
        float dispatchKw,
        double stepSeconds)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);

        float requestKw = Request(spec, storedKwh, mode, homeNetKwBeforeBattery, dispatchKw);
        return Apply(spec, storedKwh, requestKw, stepSeconds);
    }

    /// <summary>
    /// What the mode asks for, before any limit is applied.
    /// </summary>
    /// <param name="spec">The battery's parameters.</param>
    /// <param name="storedKwh">Stored energy, kWh.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="homeNetKwBeforeBattery">Home net load excluding the battery, kW.</param>
    /// <param name="dispatchKw">Commanded power, kW.</param>
    /// <returns>Requested metered power, kW.</returns>
    public static float Request(
        BatterySpec spec,
        double storedKwh,
        BatteryMode mode,
        float homeNetKwBeforeBattery,
        float dispatchKw)
    {
        ArgumentNullException.ThrowIfNull(spec);

        switch (mode)
        {
            case BatteryMode.Idle:
                return 0.0f;

            case BatteryMode.SelfConsumption:
                // Drive the home's net load towards zero: absorb an export, cover an import. The
                // sign flip is the entire rule - a home exporting 3 kW asks the battery to charge
                // at 3 kW, which is +3 in this convention.
                return -homeNetKwBeforeBattery;

            case BatteryMode.Backup:
                // Charge towards full and then sit. Never discharges: that is what reserving for an
                // outage means, and a backup battery that discharged for self-consumption would
                // not be in backup mode.
                return storedKwh < spec.CapacityKwh ? spec.MaxChargeKw : 0.0f;

            case BatteryMode.VppDispatch:
                return dispatchKw;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(mode), mode, "Unknown battery mode.");
        }
    }

    /// <summary>
    /// Applies a requested power within the battery's rated and energy limits.
    /// <para>
    /// Separate from <see cref="Step"/> because decision 0039's step 4 applies a dispatch override
    /// <i>after</i> local control, so the engine needs to clamp a power it did not derive from a
    /// mode - and because this is the function the bounding property tests should exercise
    /// directly, without a mode in the way.
    /// </para>
    /// </summary>
    /// <param name="spec">The battery's parameters.</param>
    /// <param name="storedKwh">Stored energy at the start of the step, kWh.</param>
    /// <param name="requestKw">Requested metered power, kW: positive charges, negative discharges.</param>
    /// <param name="stepSeconds">Step length, seconds.</param>
    /// <returns>Metered power, the new state of charge, and any curtailment.</returns>
    public static BatteryResult Apply(
        BatterySpec spec, double storedKwh, float requestKw, double stepSeconds)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);

        double hours = stepSeconds / 3600.0;

        if (requestKw > 0.0f)
        {
            // --- Charging ---
            float ratedLimited = Math.Min(requestKw, spec.MaxChargeKw);

            // Room left, expressed at the meter: metered energy E puts E * eta into storage, so
            // the headroom in metered terms is space / eta. Dividing here rather than multiplying
            // later is what stops a full battery drawing a step's worth of power for nothing.
            double spaceKwh = Math.Max(0.0, spec.CapacityKwh - storedKwh);
            double meteredHeadroomKwh = spaceKwh / spec.ChargeEfficiency;
            double energyLimitedKw = meteredHeadroomKwh / hours;

            float powerKw = (float)Math.Min(ratedLimited, energyLimitedKw);
            double stored = storedKwh + (powerKw * hours * spec.ChargeEfficiency);

            // Clamp against float rounding only, and never in the direction that would move the
            // state on its own: the ceiling is capacity OR wherever the battery already was, so a
            // pack somehow above capacity is not silently drained to fit.
            stored = Math.Min(stored, Math.Max(spec.CapacityKwh, storedKwh));

            return new BatteryResult(powerKw, stored, Math.Abs(requestKw - powerKw));
        }

        if (requestKw < 0.0f)
        {
            // --- Discharging ---
            float requestedMagnitude = -requestKw;
            float ratedLimited = Math.Min(requestedMagnitude, spec.MaxDischargeKw);

            // Energy above the floor, expressed at the meter: drawing E from storage delivers
            // E * eta, so the deliverable energy is available * eta.
            double deliverableKwh =
                spec.AvailableAboveReserveKwh(storedKwh) * spec.DischargeEfficiency;
            double energyLimitedKw = deliverableKwh / hours;

            float magnitude = (float)Math.Min(ratedLimited, energyLimitedKw);
            double drawnFromStorage = magnitude * hours / spec.DischargeEfficiency;

            // The floor clamp must never RAISE the state of charge. Written as
            // Math.Max(stored - drawn, ReserveFloorKwh), it did: a battery sitting below its own
            // floor - legal, since the floor is a discharge limit and not a physical bound, and
            // reachable by raising the floor on an installed pack - delivered zero power and had
            // its state of charge lifted to the floor, creating energy from nothing. Found by
            // PLAN.md 1.4's conservation property test at 0.698 kWh stored against a 2.037 kWh
            // floor, where it invented 1.34 kWh. So the floor is only ever as high as where the
            // battery already was.
            double floor = Math.Min(spec.ReserveFloorKwh, storedKwh);
            double stored = Math.Max(storedKwh - drawnFromStorage, floor);

            return new BatteryResult(
                -magnitude, stored, Math.Abs(requestedMagnitude - magnitude));
        }

        return new BatteryResult(0.0f, storedKwh, 0.0f);
    }

    /// <summary>
    /// The energy a battery could deliver to the meter over a window, if nothing interrupted it.
    /// <para>
    /// Exposed because it is what <c>PLAN.md</c> 1.4's metamorphic test is about - doubling capacity
    /// must never reduce it - and because Phase 3 needs to offer a fleet capability before
    /// dispatching it, which means asking this question rather than discovering the answer by
    /// trying.
    /// </para>
    /// </summary>
    /// <param name="spec">The battery's parameters.</param>
    /// <param name="storedKwh">Stored energy, kWh.</param>
    /// <param name="windowSeconds">Length of the dispatch window, seconds.</param>
    /// <returns>Deliverable energy at the meter, kWh.</returns>
    public static double DeliverableEnergyKwh(
        BatterySpec spec, double storedKwh, double windowSeconds)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowSeconds);

        // Limited by stored energy above the floor, and by how much the rated power can move in the
        // window. Whichever binds first is the honest answer.
        double fromEnergy = spec.AvailableAboveReserveKwh(storedKwh) * spec.DischargeEfficiency;
        double fromPower = spec.MaxDischargeKw * (windowSeconds / 3600.0);

        return Math.Min(fromEnergy, fromPower);
    }
}
