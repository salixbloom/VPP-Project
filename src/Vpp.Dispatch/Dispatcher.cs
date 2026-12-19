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
/// Decision 0055: the thinnest possible "deliver X kW" surface - no pool selection (2.5), no ramp
/// coordination or backfill (full 2.6). Given a target device list, filters every one through
/// <see cref="EnrollmentValidator"/> before building anything, so a command that violates an
/// enrollment term is never constructed, let alone published.
/// </summary>
public sealed class Dispatcher(DeviceRegistry registry, FleetState fleetState, EventHistory history)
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

            DenialReason denial = EnrollmentValidator.Validate(
                device, snapshot, history, setpointKw, startTimeSeconds, durationSeconds);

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

            history.RecordIssued(deviceId, startTimeSeconds, durationSeconds);
            outcomes.Add(new DispatchOutcome(deviceId, command, DenialReason.None));
        }

        return outcomes;
    }

    /// <summary>The circuit to publish a device's command to, or null if unknown (decision 0055 -
    /// the caller, not this class, decides what to do with an unaddressable command).</summary>
    public uint? CircuitFor(uint deviceId) => registry.CircuitFor(deviceId);
}
