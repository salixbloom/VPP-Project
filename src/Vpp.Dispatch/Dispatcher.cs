using Contracts.V1;
using Vpp.Fleet;

namespace Vpp.Dispatch;

/// <summary>One device's outcome from a dispatch request: either a command to publish, or why
/// none was built for it.</summary>
/// <param name="DeviceId">The device requested.</param>
/// <param name="Command">The command to publish, or null if <paramref name="Denial"/> is not
/// <see cref="DenialReason.None"/>.</param>
/// <param name="Denial">Why no command was built, or <see cref="DenialReason.None"/> if one was.</param>
public sealed record DispatchOutcome(uint DeviceId, DispatchCommand? Command, DenialReason Denial);

/// <summary>
/// The outcome of an aggregate "deliver X kW" request against a candidate pool - decision 0058.
/// </summary>
/// <param name="Outcomes">Every candidate actually attempted, in the order it was tried - a
/// device present in the pool but never needed to meet the target does not appear here at
/// all.</param>
/// <param name="TargetKw">The requested magnitude.</param>
/// <param name="AchievedKw">How much was actually committed, magnitude - never exceeds
/// <see cref="TargetKw"/>.</param>
public readonly record struct DispatchTargetResult(
    IReadOnlyList<DispatchOutcome> Outcomes, float TargetKw, float AchievedKw)
{
    /// <summary>How much of the target could not be committed to any candidate.</summary>
    public float ShortfallKw => TargetKw - AchievedKw;
}

/// <summary>
/// Decision 0055's "deliver X kW" surface, extended by decision 0058 (2.6) to split an aggregate
/// target across a pool's members by availability and state of charge, backfilling a denied
/// member's share from whichever candidates were not already tried, and by decision 0059 (2.7)
/// to refuse any device on a circuit currently known to be under a <c>GridConstraint</c>. Given a
/// target device list, filters every one through <see cref="EnrollmentValidator"/> before
/// building anything, so a command that violates an enrollment term - or worsens a constrained
/// circuit - is never constructed, let alone published.
/// </summary>
/// <param name="constraints">
/// Optional: when supplied, every device is checked against it. <c>null</c> (the default)
/// preserves every pre-existing call site's behaviour of never refusing on this ground - the
/// same backward-compatible extension decision 0059 made for
/// <see cref="EnrollmentValidator.Validate"/>'s own new parameter.
/// </param>
public sealed class Dispatcher(
    DeviceRegistry registry, FleetState fleetState, EventHistory history, CircuitConstraintTracker? constraints = null)
{
    private long _nextCommandId;

    /// <summary>
    /// Validates and builds commands for every requested device at <paramref name="startTimeSeconds"/>.
    /// Devices that fail validation are omitted from <see cref="DispatchOutcome.Command"/> but
    /// still appear in the result, with their reason - a partial request is not a failed one.
    /// </summary>
    public IReadOnlyList<DispatchOutcome> Dispatch(
        IReadOnlyList<uint> deviceIds, float setpointKw, long startTimeSeconds, uint durationSeconds)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);

        List<DispatchOutcome> outcomes = new(deviceIds.Count);
        foreach (uint deviceId in deviceIds)
        {
            DeviceInfo? device = registry.Find(deviceId);
            DeviceSnapshot? snapshot = fleetState.Snapshot(deviceId, startTimeSeconds);

            // A device whose circuit cannot be resolved is not treated as constrained - the same
            // "unrepresentable, not wrong" stance decision 0057 already takes for CircuitConstraintTracker
            // itself: there is nothing to check against, not evidence of a problem.
            uint? circuitId = registry.CircuitFor(deviceId);
            bool circuitConstrained = constraints is not null && circuitId is not null
                && constraints.Blocks(circuitId.Value, setpointKw);

            DenialReason denial = EnrollmentValidator.Validate(
                device, snapshot, history, setpointKw, startTimeSeconds, durationSeconds, circuitConstrained);

            if (denial != DenialReason.None)
            {
                outcomes.Add(new DispatchOutcome(deviceId, null, denial));
                continue;
            }

            DispatchCommand command = new()
            {
                CommandId = (ulong)Interlocked.Increment(ref _nextCommandId),
                DeviceId = deviceId,
                StartTimeSeconds = startTimeSeconds,
                DurationSeconds = durationSeconds,
                SetpointKw = setpointKw,
            };

            // Charging and holding prepare for a call. Only a discharge is one, under the owner's daily limit.
            if (setpointKw < 0)
            {
                history.RecordIssued(deviceId, startTimeSeconds, durationSeconds);
            }

            outcomes.Add(new DispatchOutcome(deviceId, command, DenialReason.None));
        }

        return outcomes;
    }

    /// <summary>The circuit to publish a device's command to, or null if unknown (decision 0055 -
    /// the caller, not this class, decides what to do with an unaddressable command).</summary>
    public uint? CircuitFor(uint deviceId) => registry.CircuitFor(deviceId);

    /// <summary>
    /// Splits <paramref name="targetKw"/> (a discharge magnitude) across
    /// <paramref name="candidateDeviceIds"/> by effective capacity, dispatching each allocated
    /// share through <see cref="Dispatch"/> - so every rule <see cref="EnrollmentValidator"/>
    /// enforces still applies to each individual share - and backfilling any denied share from
    /// whichever candidates were not already tried, repeating until the target is met or every
    /// candidate has been tried once. Decision 0058: PLAN-phase2.md 2.6's "split the target by
    /// availability, state of charge" and "backfill shortfalls from reserve devices".
    /// </summary>
    public DispatchTargetResult DispatchTarget(
        IReadOnlyList<uint> candidateDeviceIds, float targetKw, long startTimeSeconds, uint durationSeconds)
    {
        ArgumentNullException.ThrowIfNull(candidateDeviceIds);

        List<(uint DeviceId, float CapacityKw)> candidates = [];
        foreach (uint deviceId in candidateDeviceIds)
        {
            DeviceInfo? device = registry.Find(deviceId);
            DeviceSnapshot? snapshot = fleetState.Snapshot(deviceId, startTimeSeconds);
            if (device is null || snapshot is null)
            {
                continue; // nothing to size an allocation against - decision 0056's "unrepresentable, not wrong".
            }

            candidates.Add((deviceId, AvailableDischargeKw(device, snapshot, durationSeconds)));
        }

        HashSet<uint> tried = [];
        List<DispatchOutcome> outcomes = [];
        float committed = 0f;

        // Bounded by construction: every round either exhausts the reserve (the first `if` below)
        // or tries at least one new candidate, so at most candidates.Count rounds ever run.
        for (int round = 0; round < candidates.Count; round++)
        {
            float remainingTarget = targetKw - committed;
            if (remainingTarget <= 0f)
            {
                break;
            }

            List<(uint DeviceId, float CapacityKw)> reserve =
                [.. candidates.Where(c => !tried.Contains(c.DeviceId))];
            if (reserve.Count == 0)
            {
                break;
            }

            IReadOnlyList<Allocation> allocations = TargetAllocator.Allocate(reserve, remainingTarget);
            if (allocations.Count == 0)
            {
                break; // no remaining candidate has any capacity left to give.
            }

            foreach (Allocation allocation in allocations)
            {
                tried.Add(allocation.DeviceId);
                DispatchOutcome outcome =
                    Dispatch([allocation.DeviceId], allocation.SetpointKw, startTimeSeconds, durationSeconds)[0];
                outcomes.Add(outcome);

                // A denied share simply never joins `committed`, so the next round's
                // remainingTarget already reflects it - the same backfill path whether the
                // device was denied or the allocator merely ran out of capacity to offer at all.
                if (outcome.Command is not null)
                {
                    committed += Math.Abs(allocation.SetpointKw);
                }
            }
        }

        return new DispatchTargetResult(outcomes, targetKw, committed);
    }

    /// <summary>
    /// How much this device could discharge over <paramref name="durationSeconds"/> without
    /// crossing its reserve floor - the same bound <see cref="EnrollmentValidator"/> enforces
    /// reactively, computed here proactively so the allocator does not hand a low-SoC device a
    /// share it cannot sustain for the full request. The result is also bounded by the
    /// snapshot's confidence-adjusted available discharge power.
    /// </summary>
    public static float AvailableDischargeKw(DeviceInfo device, DeviceSnapshot snapshot, uint durationSeconds)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (device.CapacityKwh <= 0 || durationSeconds == 0)
        {
            return snapshot.AvailableDischargeKw;
        }

        double durationHours = durationSeconds / 3600.0;
        double headroomKwh = (snapshot.LastStateOfChargeFraction - device.ReserveFloorFraction) * device.CapacityKwh;
        float sustainableKw = headroomKwh <= 0 ? 0f : (float)(headroomKwh / durationHours);
        return Math.Min(snapshot.AvailableDischargeKw, sustainableKw);
    }
}
