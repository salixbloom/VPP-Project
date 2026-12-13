namespace Sim.Core.Communications;

/// <summary>Power requested at the device meter over a half-open simulation interval.</summary>
public readonly record struct DeviceCommand(
    ulong CommandId, uint DeviceId, long StartTimeSeconds, uint DurationSeconds, float SetpointKw);

/// <summary>A device's decision on a dispatch request.</summary>
public enum DeviceCommandResult
{
    /// <summary>No decision has been made.</summary>
    Unspecified = 0,

    /// <summary>The requested target was accepted.</summary>
    Accepted,

    /// <summary>The device accepted a target of smaller magnitude.</summary>
    Partial,

    /// <summary>The device is not enrolled.</summary>
    RejectedNotEnrolled,

    /// <summary>The request conflicts with charge limits or the vendor charge threshold.</summary>
    RejectedStateOfCharge,

    /// <summary>The device cannot act on the request or the requested window has expired.</summary>
    RejectedEventLimit,
}

/// <summary>A delivered command decision, timestamped at link delivery.</summary>
public readonly record struct DeviceAcknowledgement(
    ulong CommandId, uint DeviceId, long SimTimeSeconds, DeviceCommandResult Result, float AcceptedKw);

/// <summary>A device reading with its original sample time.</summary>
public readonly record struct DeviceObservation(
    uint DeviceId, long SimTimeSeconds, float PowerKw, float StateOfChargeFraction,
    float TemperatureC, bool UnderDispatch, bool IsHeartbeat = false);

/// <summary>Freshness of the most recent observation received from a device.</summary>
public enum DeviceReadingStatus
{
    /// <summary>No reading has arrived.</summary>
    Missing,

    /// <summary>The last reading is within the requested age limit.</summary>
    Fresh,

    /// <summary>The last reading exceeds the requested age limit.</summary>
    Stale,
}
