using System.Collections.Concurrent;
using Contracts.V1;

namespace Vpp.Dispatch;

/// <summary>
/// What the VPP has itself issued to each device, plus which devices have come back opted out.
/// Decision 0055: counts commands *issued*, not acknowledged - the per-day/per-duration limits
/// are on what the VPP asks for, which it controls directly.
/// </summary>
public sealed class EventHistory
{
    private const long SecondsPerDay = 86_400;

    private readonly ConcurrentDictionary<uint, List<IssuedEvent>> _eventsByDevice = new();
    private readonly ConcurrentDictionary<uint, long> _optedOutAt = new();
    private readonly ConcurrentDictionary<ulong, CommandAcknowledgement> _acknowledgements = new();

    private readonly record struct IssuedEvent(long StartTimeSeconds, uint DurationSeconds);

    /// <summary>Records a command the VPP is about to issue to a device.</summary>
    public void RecordIssued(uint deviceId, long startTimeSeconds, uint durationSeconds)
    {
        List<IssuedEvent> events = _eventsByDevice.GetOrAdd(deviceId, static _ => []);
        lock (events)
        {
            events.Add(new IssuedEvent(startTimeSeconds, durationSeconds));
        }
    }

    /// <summary>How many events were issued to a device on the same day (decision 0003's sim-time
    /// epoch, split into 86,400 s days) as <paramref name="simTimeSeconds"/>.</summary>
    public int EventsOnSameDay(uint deviceId, long simTimeSeconds)
    {
        if (!_eventsByDevice.TryGetValue(deviceId, out List<IssuedEvent>? events))
        {
            return 0;
        }

        long day = DayOf(simTimeSeconds);
        lock (events)
        {
            return events.Count(e => DayOf(e.StartTimeSeconds) == day);
        }
    }

    /// <summary>
    /// Marks a device opted out as of a sim time - decision 0055: only ever called for
    /// <c>DISPATCH_RESULT_REJECTED_OCCUPANT_OVERRIDE</c>, never for <c>REJECTED_OFFLINE</c>,
    /// which is a different, possibly-transient lifecycle.
    /// </summary>
    public void RecordOptOut(uint deviceId, long simTimeSeconds) => _optedOutAt[deviceId] = simTimeSeconds;

    /// <summary>Whether a device has ever come back opted out. Decision 0055: cleared implicitly
    /// by <c>FleetState</c>'s own confidence mechanism, not a second expiry here - a device that
    /// has since reported fresh telemetry is "live" regardless of this flag, and
    /// <see cref="EnrollmentValidator"/> checks confidence separately.</summary>
    public bool IsKnownOptedOut(uint deviceId) => _optedOutAt.ContainsKey(deviceId);

    /// <summary>Records the device's decision once per command, even when MQTT redelivers it.</summary>
    public void RecordAcknowledgement(DispatchAck ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        _acknowledgements.TryAdd(ack.CommandId,
            new CommandAcknowledgement(ack.DeviceId, ack.Result, ack.AcceptedKw));
    }

    public CommandAcknowledgement? FindAcknowledgement(ulong commandId) =>
        _acknowledgements.TryGetValue(commandId, out CommandAcknowledgement ack) ? ack : null;

    /// <summary>Rounds down, not toward zero, so times before the epoch fall on the right day.</summary>
    private static long DayOf(long simTimeSeconds)
    {
        long day = simTimeSeconds / SecondsPerDay;
        return simTimeSeconds % SecondsPerDay < 0 ? day - 1 : day;
    }
}

/// <summary>Acknowledged device setpoint, distinct from measured delivery.</summary>
public readonly record struct CommandAcknowledgement(uint DeviceId, DispatchResult Result, float AcceptedKw);
