using Contracts.V1;

namespace Vpp.Rules;

/// <summary>
/// The outcome of evaluating one facility against a profile.
/// </summary>
/// <param name="DeviceId">The facility evaluated.</param>
/// <param name="IsEligible">Whether it qualifies.</param>
/// <param name="Reasons">
/// Every rule it failed, in <see cref="EligibilityReason"/> order, or a single
/// <see cref="EligibilityReason.Eligible"/> when it passes. <b>All</b> failures are reported rather
/// than the first: a dashboard showing only "below minimum rating" for a device that is also
/// unenrolled and unmetered would send someone to fix the wrong thing.
/// </param>
public readonly record struct EligibilityResult(
    uint DeviceId,
    bool IsEligible,
    IReadOnlyList<EligibilityReason> Reasons);

/// <summary>
/// Evaluates a single facility against a <see cref="RulesProfile"/> - <c>PLAN-phase2.md</c> 2.0's
/// eligible-facility definition, as enacted (decision 0052).
/// <para>
/// <b>A pure function of (snapshot, profile).</b> 2.4 requires exactly that, and it is what lets
/// eligibility be recomputed continuously as state and freshness change without the answer
/// depending on when it was last asked.
/// </para>
/// </summary>
public static class FacilityEligibility
{
    /// <summary>
    /// Device kinds that are eligible resources outright - storage and generation the statute names
    /// directly, rather than through the "other resource" catch-all the open-interpretation flags
    /// govern.
    /// <para>
    /// An EV charger is included because the vehicle behind it is storage; a battery obviously so.
    /// A heat pump and a water heater are <i>not</i> here: they qualify only as "other resource",
    /// which is what <see cref="RulesProfile.ThermostatsAreEligibleResources"/> decides.
    /// </para>
    /// <para>
    /// <b>The statute's "fuel cell" and "generator" categories have no representation here, and
    /// that is a modelling gap rather than a judgement.</b> <c>Contracts.V1.DeviceKind</c> carries
    /// no such kinds, because the Phase 1 fleet is a residential one that has none. Adding either
    /// device to the simulation means adding a kind to the registry contract <i>and</i> a row here;
    /// until then an eligibility answer for a fuel cell is unrepresentable, not wrong.
    /// </para>
    /// </summary>
    private static readonly HashSet<DeviceKind> NamedEligibleKinds =
    [
        DeviceKind.Battery,
        DeviceKind.EvCharger,
    ];

    /// <summary>
    /// Device kinds governed by the thermostat open interpretation - thermally controlled loads
    /// whose flexibility is a comfort trade.
    /// </summary>
    private static readonly HashSet<DeviceKind> ThermostatKinds =
    [
        DeviceKind.HeatPump,
        DeviceKind.WaterHeater,
    ];

    /// <summary>
    /// Evaluates one facility.
    /// </summary>
    /// <param name="facility">The facility, as the VPP currently believes it to be.</param>
    /// <param name="profile">The active rules profile.</param>
    /// <returns>Eligibility and every reason it failed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public static EligibilityResult Evaluate(FacilitySnapshot facility, RulesProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        List<EligibilityReason> reasons = [];

        if (!profile.WholesaleMarketAccess)
        {
            // Not a property of the device. Reported first and on its own, because listing a
            // device's individual shortcomings under a profile that admits nothing to a market
            // would imply they were the reason.
            return new EligibilityResult(
                facility.DeviceId, false, [EligibilityReason.NoWholesaleMarketAccess]);
        }

        if (!IsEligibleResourceType(facility.Kind, profile))
        {
            reasons.Add(EligibilityReason.ResourceTypeNotEligible);
        }

        if (facility.RatedKw < profile.MinimumFacilityKw)
        {
            reasons.Add(EligibilityReason.BelowMinimumRating);
        }

        if (facility.RatedKw > profile.MaximumFacilityKw)
        {
            reasons.Add(EligibilityReason.AboveMaximumRating);
        }

        if (!facility.BehindRetailMeter)
        {
            reasons.Add(EligibilityReason.NotBehindRetailMeter);
        }

        if (!facility.DispatchableOnSignal)
        {
            reasons.Add(EligibilityReason.NotDispatchableOnSignal);
        }

        if (!facility.HasSettlementGradeMetering)
        {
            reasons.Add(EligibilityReason.InsufficientMetering);
        }

        if (!facility.Enrolled)
        {
            reasons.Add(EligibilityReason.NotEnrolled);
        }

        AddDeliveryReasons(facility, profile, reasons);

        return reasons.Count == 0
            ? new EligibilityResult(facility.DeviceId, true, [EligibilityReason.Eligible])
            : new EligibilityResult(facility.DeviceId, false, reasons);
    }

    /// <summary>
    /// Applies the enacted delivery test. Split out because it is the only part of eligibility that
    /// reads live state, and decision 0052 turns on it.
    /// </summary>
    /// <param name="facility">The facility.</param>
    /// <param name="profile">The active profile.</param>
    /// <param name="reasons">Reason list to append to.</param>
    private static void AddDeliveryReasons(
        FacilitySnapshot facility, RulesProfile profile, List<EligibilityReason> reasons)
    {
        // Staleness is checked before deliverability, and short-circuits it. Under the permissive
        // reading the test is "can it give *something*", and a stale snapshot's DeliverableKw is a
        // memory rather than a measurement - treating it as evidence would let a device that went
        // dark during an event keep its eligibility on the strength of its last good reading.
        if (!facility.ReadingIsFresh)
        {
            reasons.Add(EligibilityReason.ReadingIsStale);
            return;
        }

        if (facility.SecondsToDeliver > profile.DeliveryDeadlineSeconds)
        {
            reasons.Add(EligibilityReason.TooSlowToDeliver);
            return;
        }

        switch (profile.DeliveryTest)
        {
            case DeliveryTest.AnyDispatchableReduction:
                if (facility.DeliverableKw <= 0.0)
                {
                    reasons.Add(EligibilityReason.NothingDeliverableRightNow);
                }

                break;

            case DeliveryTest.FullRatedCapacity:
                if (facility.DeliverableKw < facility.RatedKw)
                {
                    reasons.Add(EligibilityReason.CannotDeliverFullRating);
                }

                break;

            default:
                throw new InvalidOperationException(
                    $"Unknown delivery test {profile.DeliveryTest}. A new reading of the statute " +
                    "needs its own case here and its own Regulatory test.");
        }
    }

    /// <summary>
    /// Whether this device kind is an eligible resource under the profile's open interpretations.
    /// </summary>
    /// <param name="kind">The device kind.</param>
    /// <param name="profile">The active profile.</param>
    /// <returns><c>true</c> if the type qualifies.</returns>
    private static bool IsEligibleResourceType(DeviceKind kind, RulesProfile profile)
    {
        if (NamedEligibleKinds.Contains(kind))
        {
            return true;
        }

        if (ThermostatKinds.Contains(kind))
        {
            return profile.ThermostatsAreEligibleResources;
        }

        if (kind == DeviceKind.SolarPv)
        {
            return profile.StandaloneSolarIsEligible;
        }

        // Base load is not a resource - it is what the home draws regardless - and an unspecified
        // kind is a registry defect rather than a resource. Neither is governed by a flag.
        return false;
    }
}
