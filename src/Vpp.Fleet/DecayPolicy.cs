using Contracts.V1;

namespace Vpp.Fleet;

/// <summary>
/// How long a device's last reading stays trustworthy with nothing new arriving. Decision 0054:
/// directional, not measured - storage-like devices (slower-changing state) decay slower than
/// setpoint-driven ones, and every horizon sits comfortably above decision 0048's 60 s normal
/// heartbeat so on-schedule reporting never erodes confidence.
/// </summary>
public static class DecayPolicy
{
    /// <summary>Used for <see cref="DeviceKind.Unspecified"/> and any kind not listed below.</summary>
    public const float DefaultHorizonSeconds = 120f;

    private static readonly Dictionary<DeviceKind, float> HorizonSecondsByKind = new()
    {
        [DeviceKind.Battery] = 300f,
        [DeviceKind.EvCharger] = 180f,
        [DeviceKind.SolarPv] = 180f,
        [DeviceKind.BaseLoad] = 180f,
        [DeviceKind.Lighting] = 180f,
        [DeviceKind.HeatPump] = 120f,
        [DeviceKind.WaterHeater] = 120f,
    };

    /// <summary>The decay horizon for a device kind, in seconds.</summary>
    public static float HorizonSeconds(DeviceKind kind) =>
        HorizonSecondsByKind.GetValueOrDefault(kind, DefaultHorizonSeconds);
}
