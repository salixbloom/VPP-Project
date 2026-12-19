using Contracts.V1;

namespace Vpp.Rules;

/// <summary>
/// What the eligibility rules evaluate: one facility as the VPP currently believes it to be.
/// <para>
/// <b>This is a VPP-side view, built from <c>Contracts</c> messages, never from sim internals.</b>
/// That is a standing rule of these phases and an architecture test enforces it. 2.2 and 2.3 own
/// populating this from <c>DeviceInfo</c> and <c>DeviceReading</c>; the rules here never reach for
/// a device themselves.
/// </para>
/// <para>
/// <b>It carries live state, not just configuration, and that is the enacted statute's doing.</b>
/// Under the September 30 draft's "brought online within 15 minutes", eligibility was a property of
/// a device's nameplate. Under the enacted "deliver electricity within 15 minutes" it depends on
/// what the device can do right now - a water heater mid-recovery with a satisfied tank has no
/// reduction to give. See decision 0052.
/// </para>
/// </summary>
/// <param name="DeviceId">The device this describes.</param>
/// <param name="Kind">Device type, which decides whether an open-interpretation flag applies.</param>
/// <param name="RatedKw">
/// Nameplate rating, kW, as a magnitude. Compared against the profile's facility bounds.
/// </param>
/// <param name="BehindRetailMeter">
/// Whether the facility sits behind a retail meter, as the eligible-facility definition requires.
/// </param>
/// <param name="DispatchableOnSignal">
/// Whether the facility responds to a dispatch signal at all. A device that only reports is not
/// dispatchable however well it meters.
/// </param>
/// <param name="HasSettlementGradeMetering">
/// Whether metering and telemetry are sufficient to dispatch and settle the facility, which the
/// statute requires of the facility rather than permitting the utility to impose beyond it.
/// </param>
/// <param name="SecondsToDeliver">
/// How long this facility would take to begin delivering, seconds, given its present state.
/// Compared against the profile's deadline.
/// </param>
/// <param name="DeliverableKw">
/// How much it could actually deliver within that deadline from its present state, kW. Zero for a
/// device with nothing to give right now even though its nameplate qualifies - the case that makes
/// eligibility time-varying.
/// </param>
/// <param name="Enrolled">Whether the owner has enrolled the device for dispatch.</param>
/// <param name="ReadingIsFresh">
/// Whether the VPP's belief about this facility is current enough to act on. 2.2 owns the decay
/// that sets this. A stale facility is never treated as deliverable - under the permissive reading
/// it would otherwise be enough for <see cref="DeliverableKw"/> to be unknown-but-positive.
/// </param>
public readonly record struct FacilitySnapshot(
    uint DeviceId,
    DeviceKind Kind,
    double RatedKw,
    bool BehindRetailMeter,
    bool DispatchableOnSignal,
    bool HasSettlementGradeMetering,
    int SecondsToDeliver,
    double DeliverableKw,
    bool Enrolled,
    bool ReadingIsFresh);

/// <summary>
/// Why a facility is or is not eligible - <c>PLAN-phase2.md</c> 2.4 requires reason codes "for the
/// dashboard and for audit", and every ineligible device must carry at least one.
/// <para>
/// <b>Rating and deliverability are deliberately separate codes.</b> Decision 0052: under the
/// enacted delivery test a device can be eligible at 14:00 and ineligible at 14:05 with no
/// configuration change, so a dashboard that collapsed both into "ineligible" would show devices
/// flickering with no explanation. <see cref="BelowMinimumRating"/> is permanent for that device;
/// <see cref="NothingDeliverableRightNow"/> is a statement about this instant.
/// </para>
/// <para>
/// <b>Values are a contract</b>, like <c>DrawPurpose</c>'s and <c>HouseholdSchedule</c>'s: reason
/// codes are stored with audit records, so append but never reorder.
/// </para>
/// </summary>
public enum EligibilityReason
{
    /// <summary>The facility meets every rule in the active profile.</summary>
    Eligible = 0,

    /// <summary>Rated below the profile's minimum facility capacity.</summary>
    BelowMinimumRating = 1,

    /// <summary>
    /// Rated above the profile's maximum facility capacity - the ceiling the enacted text added.
    /// </summary>
    AboveMaximumRating = 2,

    /// <summary>Not behind a retail meter.</summary>
    NotBehindRetailMeter = 3,

    /// <summary>Does not respond to a dispatch signal.</summary>
    NotDispatchableOnSignal = 4,

    /// <summary>Metering or telemetry insufficient to dispatch and settle it.</summary>
    InsufficientMetering = 5,

    /// <summary>Cannot begin delivering within the profile's deadline.</summary>
    TooSlowToDeliver = 6,

    /// <summary>
    /// Nameplate qualifies and the device is fast enough, but it has nothing to deliver from its
    /// present state. <b>Time-varying</b>, unlike every code above it.
    /// </summary>
    NothingDeliverableRightNow = 7,

    /// <summary>
    /// Cannot deliver its full rated capacity within the deadline, under the strict reading of the
    /// delivery test. Never produced under the permissive reading.
    /// </summary>
    CannotDeliverFullRating = 8,

    /// <summary>This device type is not an eligible resource under the active profile.</summary>
    ResourceTypeNotEligible = 9,

    /// <summary>The owner has not enrolled this device for dispatch.</summary>
    NotEnrolled = 10,

    /// <summary>
    /// The VPP's belief about this facility is too stale to act on. Distinct from
    /// <see cref="NothingDeliverableRightNow"/>: that says the device has nothing to give, this says
    /// the VPP does not know what it has.
    /// </summary>
    ReadingIsStale = 11,

    /// <summary>The active profile grants no wholesale market access at all.</summary>
    NoWholesaleMarketAccess = 12,
}
