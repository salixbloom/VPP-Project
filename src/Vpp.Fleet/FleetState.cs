using System.Collections.Concurrent;
using Contracts.V1;

namespace Vpp.Fleet;

/// <summary>One device's state as of the last reading recorded for it.</summary>
/// <param name="DeviceId">The device.</param>
/// <param name="LastSimTimeSeconds">The sim time the last recorded reading described.</param>
/// <param name="LastPowerKw">The last recorded power reading.</param>
/// <param name="LastStateOfChargeFraction">The last recorded state of charge, 0 for devices that store nothing.</param>
/// <param name="LastTemperatureC">The last recorded device-relevant temperature.</param>
/// <param name="Confidence">
/// How much this reading can still be trusted at the time it was queried, 1.0 (just arrived) down
/// to 0.0 (older than the device kind's decay horizon). Decision 0054.
/// </param>
/// <param name="AvailableDischargeKw">
/// <c>Confidence * DeviceInfo.MaxDischargeKw</c> when the device is in the registry, 0 otherwise.
/// Never exceeds the nameplate rating by construction - decision 0054.
/// </param>
/// <param name="AvailableChargeKw">Same as <see cref="AvailableDischargeKw"/>, for <c>MaxChargeKw</c>.</param>
/// <param name="UnderDispatch">Whether the last reported reading was under dispatch.</param>
public sealed record DeviceSnapshot(
    uint DeviceId,
    long LastSimTimeSeconds,
    float LastPowerKw,
    float LastStateOfChargeFraction,
    float LastTemperatureC,
    float Confidence,
    float AvailableDischargeKw,
    float AvailableChargeKw,
    bool UnderDispatch = false);

/// <summary>
/// What the VPP currently believes about every device, from telemetry alone - PLAN-phase2.md 2.2.
/// Confidence is computed lazily against a caller-supplied sim time rather than ticked by a
/// background timer (decision 0054), which makes this class a pure function of (recorded
/// readings, query time): no background service, Docker-free, correct under the simulation's own
/// clock rather than wall time (decision 0003).
/// <para>
/// Thread-safe: the MQTT client this is fed from may deliver concurrently (see
/// <c>IngestState</c>'s identical concern).
/// </para>
/// </summary>
public sealed class FleetState(DeviceRegistry registry)
{
    private readonly ConcurrentDictionary<uint, LastReading> _lastReadings = new();

    private readonly record struct LastReading(
        long SimTimeSeconds, float PowerKw, float StateOfChargeFraction, float TemperatureC, DeviceKind Kind, bool UnderDispatch);

    /// <summary>
    /// Records a device's newest reading. The device kind is looked up from
    /// <paramref name="registry"/> once, at record time, rather than at every query - a device
    /// that is never in the registry decays on <see cref="DecayPolicy.DefaultHorizonSeconds"/>
    /// rather than being unrepresentable.
    /// </summary>
    public void Record(DeviceReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);

        DeviceKind kind = registry.Find(reading.DeviceId)?.Kind ?? DeviceKind.Unspecified;
        _lastReadings[reading.DeviceId] = new LastReading(
            reading.SimTimeSeconds, reading.PowerKw, reading.StateOfChargeFraction,
            reading.TemperatureC, kind, reading.UnderDispatch);
    }

    /// <summary>
    /// Seeds state directly from a stored row - decision 0054's restart rebuild, where there is no
    /// live <see cref="DeviceReading"/> to record, only what 2.1 persisted.
    /// </summary>
    public void Seed(uint deviceId, long simTimeSeconds, float powerKw, float stateOfChargeFraction, float temperatureC,
        bool underDispatch = false)
    {
        DeviceKind kind = registry.Find(deviceId)?.Kind ?? DeviceKind.Unspecified;
        _lastReadings[deviceId] = new LastReading(simTimeSeconds, powerKw, stateOfChargeFraction, temperatureC, kind, underDispatch);
    }

    /// <summary>A device's current snapshot at sim time <paramref name="nowSimTimeSeconds"/>, or null if
    /// nothing has ever been recorded for it.</summary>
    public DeviceSnapshot? Snapshot(uint deviceId, long nowSimTimeSeconds) =>
        _lastReadings.TryGetValue(deviceId, out LastReading last)
            ? ToSnapshot(deviceId, last, nowSimTimeSeconds)
            : null;

    /// <summary>Every device's current snapshot at sim time <paramref name="nowSimTimeSeconds"/>, ordered by device ID.</summary>
    public IReadOnlyList<DeviceSnapshot> AllSnapshots(long nowSimTimeSeconds) =>
        _lastReadings
            .ToArray()
            .OrderBy(kv => kv.Key)
            .Select(kv => ToSnapshot(kv.Key, kv.Value, nowSimTimeSeconds))
            .ToArray();

    private DeviceSnapshot ToSnapshot(uint deviceId, LastReading last, long nowSimTimeSeconds)
    {
        float age = Math.Max(0, nowSimTimeSeconds - last.SimTimeSeconds);
        float horizon = DecayPolicy.HorizonSeconds(last.Kind);
        float confidence = Math.Clamp(1f - (age / horizon), 0f, 1f);

        DeviceInfo? info = registry.Find(deviceId);
        float availableDischarge = info is null ? 0f : confidence * info.MaxDischargeKw;
        float availableCharge = info is null ? 0f : confidence * info.MaxChargeKw;

        return new DeviceSnapshot(
            deviceId, last.SimTimeSeconds, last.PowerKw, last.StateOfChargeFraction,
            last.TemperatureC, confidence, availableDischarge, availableCharge, last.UnderDispatch);
    }
}
