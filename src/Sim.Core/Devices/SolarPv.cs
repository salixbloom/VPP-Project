namespace Sim.Core.Devices;

/// <summary>
/// A rooftop PV array's fixed parameters - <c>PLAN.md</c> 1.4's "irradiance × capacity × derate,
/// inverter clipping, smoke and snow-cover factors".
/// </summary>
/// <param name="DcCapacityKw">DC nameplate capacity at standard test conditions, kW.</param>
/// <param name="InverterAcRatingKw">
/// AC rating of the inverter, kW. Residential arrays are routinely oversized relative to this -
/// a DC/AC ratio of 1.1-1.3 is normal - which is exactly why clipping is a modelled behaviour
/// rather than an edge case.
/// </param>
/// <param name="SystemDerate">
/// Combined loss factor for soiling, wiring, mismatch, inverter efficiency and temperature, in
/// <c>(0, 1]</c>. The industry convention is around 0.8-0.85.
/// </param>
public sealed record SolarPvSpec(
    float DcCapacityKw,
    float InverterAcRatingKw,
    float SystemDerate)
{
    /// <summary>Irradiance at standard test conditions, W/m². Capacity is quoted against this.</summary>
    public const float StandardIrradianceWPerM2 = 1000.0f;

    /// <summary>
    /// A typical residential array: 7 kW DC behind a 6 kW inverter, 0.84 derate. A DC/AC ratio of
    /// about 1.17, so it clips on clear summer middays and not otherwise.
    /// </summary>
    public static SolarPvSpec Typical { get; } = new(
        DcCapacityKw: 7.0f,
        InverterAcRatingKw: 6.0f,
        SystemDerate: 0.84f);

    /// <summary>Throws if any parameter is outside its physical range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is invalid.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(DcCapacityKw);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(InverterAcRatingKw);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SystemDerate);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SystemDerate, 1.0f);
    }
}

/// <summary>
/// What an array produced over one step.
/// </summary>
/// <param name="PowerKw">
/// Metered power, kW, <b>negative or zero</b>: PV only ever exports, per decision 0001's sign
/// convention. This is the form the engine's net-load sum consumes.
/// </param>
/// <param name="ClippedKw">
/// AC power lost to inverter clipping, kW as a positive magnitude. Reported because an array that
/// clips for hours is a sizing fact worth seeing, and because 1.13's comparison against real
/// generation data needs to distinguish a derate from a clip.
/// </param>
public readonly record struct SolarPvResult(float PowerKw, float ClippedKw);

/// <summary>
/// Rooftop PV output.
/// <para>
/// <b>Irradiance is an input, not a model.</b> <c>PLAN.md</c> 1.8 owns weather, including the
/// irradiance trace, so this takes plane-of-array irradiance in W/m² the same way the thermal model
/// takes outdoor temperature. Inventing a clear-sky model here would duplicate what 1.8 must build
/// and then disagree with it.
/// </para>
/// <para>
/// <b>Smoke and snow are separate multiplicative factors rather than one "weather" number</b>,
/// because they behave differently and Spokane gets both. Wildfire smoke scales irradiance down for
/// days at a time across the whole city at once - a correlated, fleet-wide derate, which is the
/// case that matters to a VPP. Snow cover is a near-total cutoff on an individual roof that clears
/// at different times depending on pitch and orientation. Collapsing them into one factor would
/// lose the distinction between a correlated loss and an uncorrelated one, and that distinction is
/// the whole question when sizing reserve.
/// </para>
/// </summary>
public static class SolarPv
{
    /// <summary>
    /// Output for one step.
    /// </summary>
    /// <param name="spec">The array's parameters.</param>
    /// <param name="planeOfArrayIrradianceWPerM2">
    /// Irradiance on the array plane, W/m². Zero at night. Values above
    /// <see cref="SolarPvSpec.StandardIrradianceWPerM2"/> are physically possible with cloud-edge
    /// enhancement and are not clamped away here - the inverter rating is what bounds output.
    /// </param>
    /// <param name="smokeFactor">
    /// Transmission through smoke, in <c>[0, 1]</c>: 1 is clear air, 0 is total obscuration.
    /// </param>
    /// <param name="snowCoverFactor">
    /// Fraction of the array still producing, in <c>[0, 1]</c>: 1 is clear panels, 0 is fully
    /// covered.
    /// </param>
    /// <returns>Metered power and any clipping.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="spec"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Irradiance is negative, or a factor is outside <c>[0, 1]</c>.
    /// </exception>
    public static SolarPvResult Output(
        SolarPvSpec spec,
        float planeOfArrayIrradianceWPerM2,
        float smokeFactor = 1.0f,
        float snowCoverFactor = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentOutOfRangeException.ThrowIfNegative(planeOfArrayIrradianceWPerM2);

        // Factors are validated rather than clamped. A caller passing 1.5 means something is wrong
        // upstream, and silently clamping would hide it while producing plausible output - the
        // failure mode that makes a simulation trusted and wrong.
        ArgumentOutOfRangeException.ThrowIfNegative(smokeFactor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(smokeFactor, 1.0f);
        ArgumentOutOfRangeException.ThrowIfNegative(snowCoverFactor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(snowCoverFactor, 1.0f);

        float effectiveIrradiance =
            planeOfArrayIrradianceWPerM2 * smokeFactor * snowCoverFactor;

        // DC output scales linearly with irradiance against the standard-conditions rating. The
        // temperature coefficient is inside SystemDerate rather than modelled separately: it needs
        // cell temperature, which needs the weather model 1.8 owns, and a fixed derate is the
        // honest placeholder rather than a guessed coefficient.
        float dcKw = spec.DcCapacityKw
            * (effectiveIrradiance / SolarPvSpec.StandardIrradianceWPerM2)
            * spec.SystemDerate;

        float acKw = Math.Min(dcKw, spec.InverterAcRatingKw);
        float clippedKw = Math.Max(0.0f, dcKw - acKw);

        // Negative because generation exports (decision 0001). Returning a positive magnitude here
        // and negating at the call site is the kind of split convention that produces a sign bug
        // nobody can find, so the sign lives with the physics.
        return new SolarPvResult(-acKw, clippedKw);
    }
}
