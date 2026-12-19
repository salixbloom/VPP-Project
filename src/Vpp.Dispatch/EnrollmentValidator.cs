using Contracts.V1;
using Vpp.Fleet;

namespace Vpp.Dispatch;

/// <summary>Why a proposed command was denied. Named after the check that failed, not the
/// eventual sim-side rejection reason - most of these are never sent at all.</summary>
public enum DenialReason
{
    /// <summary>Not denied.</summary>
    None,

    /// <summary>The device is not in the registry at all.</summary>
    UnknownDevice,

    /// <summary><c>DeviceInfo.Enrolled</c> is false.</summary>
    NotEnrolled,

    /// <summary>A past command to this device came back <c>REJECTED_OCCUPANT_OVERRIDE</c>, and
    /// nothing fresher has arrived since (decision 0055).</summary>
    KnownOptedOut,

    /// <summary>|setpoint_kw| exceeds the device's nameplate charge or discharge limit.</summary>
    ExceedsNameplate,

    /// <summary>The discharge would project the device below its reserve floor.</summary>
    BelowReserveFloor,

    /// <summary>duration_seconds exceeds <c>max_event_duration_seconds</c> (when that limit is set).</summary>
    ExceedsMaxEventDuration,

    /// <summary>The device has already reached <c>max_events_per_day</c> for the proposed day.</summary>
    ExceedsMaxEventsPerDay,

    /// <summary>
    /// The device's circuit is currently known to be under a <c>GridConstraint</c> - decision
    /// 0059, PLAN-phase2.md 2.7's "no dispatch worsens a constrained circuit". Checked ahead of
    /// every enrollment-term check below: a utility safety/reliability veto is unconditional, not
    /// something an owner's own terms can override.
    /// </summary>
    CircuitConstrained,
}

/// <summary>
/// Decision 0055: proactively enforces the enrollment terms <c>DeviceInfo</c> actually carries
/// (reserve floor, nameplate, event-count/duration limits, enrollment and known opt-out) before a
/// command is ever published - PLAN-phase2.md 2.3's "no dispatch command ever violates an owner's
/// enrollment terms" property, made true by construction rather than discovered after the fact.
/// Comfort band and EV departure deadline are NOT checked: <c>DeviceInfo</c> carries no such
/// fields, so a violation of either is unrepresentable here, not permitted (decision 0055).
/// </summary>
public static class EnrollmentValidator
{
    /// <summary>Checks one proposed command. Pure: no I/O, no mutation of any of its inputs.</summary>
    /// <param name="circuitConstrained">
    /// Whether the device's circuit is currently known to be under a <c>GridConstraint</c> -
    /// decision 0059. Defaults to <c>false</c> so every pre-existing call site (none of which
    /// knew about circuit constraints) keeps its prior behaviour unchanged.
    /// </param>
    public static DenialReason Validate(
        DeviceInfo? device,
        DeviceSnapshot? fleetSnapshot,
        EventHistory history,
        float setpointKw,
        long startTimeSeconds,
        uint durationSeconds,
        bool circuitConstrained = false)
    {
        ArgumentNullException.ThrowIfNull(history);

        if (device is null)
        {
            return DenialReason.UnknownDevice;
        }

        if (circuitConstrained)
        {
            return DenialReason.CircuitConstrained;
        }

        if (!device.Enrolled)
        {
            return DenialReason.NotEnrolled;
        }

        if (history.IsKnownOptedOut(device.DeviceId))
        {
            return DenialReason.KnownOptedOut;
        }

        // Decision 0001: positive setpoint draws from the grid (charge), negative exports
        // (discharge). Each direction is checked against its own nameplate limit.
        if (setpointKw > device.MaxChargeKw || -setpointKw > device.MaxDischargeKw)
        {
            return DenialReason.ExceedsNameplate;
        }

        if (setpointKw < 0 && fleetSnapshot is not null && device.CapacityKwh > 0)
        {
            double durationHours = durationSeconds / 3600.0;
            double projectedSoc = fleetSnapshot.LastStateOfChargeFraction
                - (Math.Abs(setpointKw) * durationHours / device.CapacityKwh);

            // A tolerance, not a stricter-than-intended boundary: a request that lands exactly on
            // the floor is allowed, and float/double arithmetic alone can put "exactly on" a few
            // ULPs on either side of it.
            const double Tolerance = 1e-6;
            if (projectedSoc < device.ReserveFloorFraction - Tolerance)
            {
                return DenialReason.BelowReserveFloor;
            }
        }

        if (device.MaxEventDurationSeconds != 0 && durationSeconds > device.MaxEventDurationSeconds)
        {
            return DenialReason.ExceedsMaxEventDuration;
        }

        if (device.MaxEventsPerDay != 0
            && history.EventsOnSameDay(device.DeviceId, startTimeSeconds) >= device.MaxEventsPerDay)
        {
            return DenialReason.ExceedsMaxEventsPerDay;
        }

        return DenialReason.None;
    }
}
