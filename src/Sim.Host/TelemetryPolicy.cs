using Sim.Core.Cities;
using Sim.Core.Communications;

namespace Sim.Host;

internal readonly record struct TelemetryPolicy(float PowerKw, float ChargeFraction, float TemperatureC)
{
    private const int HeartbeatSeconds = 60;
    private const int DispatchHeartbeatSeconds = 15;
    private const double DispatchFactor = 0.25;

    internal static TelemetryPolicy For(DeviceKind kind) => new(
        kind switch
        {
            DeviceKind.BaseLoad => 0.10f,
            DeviceKind.Battery or DeviceKind.EvCharger => 0.15f,
            DeviceKind.SolarPv => 0.20f,
            _ => 0.10f,
        }, ChargeFraction: 0.01f, TemperatureC: kind == DeviceKind.SolarPv ? 1f : 0.25f);

    internal bool ShouldReport(DeviceObservation sample, DeviceObservation? last, out bool heartbeat)
    {
        heartbeat = false;
        if (last is not DeviceObservation previous)
        {
            return true;
        }

        double scale = sample.UnderDispatch ? DispatchFactor : 1d;
        if (sample.UnderDispatch != previous.UnderDispatch
            || Math.Abs((double)sample.PowerKw - previous.PowerKw) > PowerKw * scale
            || Math.Abs((double)sample.StateOfChargeFraction - previous.StateOfChargeFraction) > ChargeFraction * scale
            || Math.Abs((double)sample.TemperatureC - previous.TemperatureC) > TemperatureC * scale)
        {
            return true;
        }

        int interval = sample.UnderDispatch ? DispatchHeartbeatSeconds : HeartbeatSeconds;
        heartbeat = sample.SimTimeSeconds - previous.SimTimeSeconds >= interval;
        return heartbeat;
    }
}
