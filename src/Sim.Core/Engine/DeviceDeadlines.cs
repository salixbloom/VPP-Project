using Sim.Core.Devices;

namespace Sim.Core.Engine;

internal static class DeviceDeadlines
{
    // Solve T(t) = steady + (T(0) - steady) * exp(-t/tau). A real
    // crossing is first observable by control at the next integer second.
    internal static long ThermalSeconds(double current, double steady, double limit, double tauSeconds)
    {
        if (!((current < limit && limit < steady) || (current > limit && limit > steady)))
        {
            return current == limit ? 0 : long.MaxValue;
        }

        double seconds = -tauSeconds * Math.Log((limit - steady) / (current - steady));
        return Ceiling(seconds);
    }

    internal static long EvSecondsUntilPowerLimit(double needKwh, double deliveredKwhPerSecond)
    {
        if (needKwh <= 0)
        {
            return 0;
        }

        return deliveredKwhPerSecond > 0 ? Floor(needKwh / deliveredKwhPerSecond) : long.MaxValue;
    }

    // Calculate a conservative deadline over any request between the two nameplate
    // limits. One float increment of stored fraction bounds each rounded update.
    internal static long BatterySecondsUntilPowerLimit(BatterySpec spec, float fraction)
    {
        if (spec.CapacityKwh <= 0)
        {
            return 0;
        }

        double rounding = ((double)MathF.BitIncrement(1f) - 1f) * spec.CapacityKwh;
        double charge = (spec.MaxChargeKw / 3600.0) * spec.ChargeEfficiency;
        double discharge = spec.MaxDischargeKw / (3600.0 * spec.DischargeEfficiency);
        double stored = fraction * spec.CapacityKwh;
        long full = charge > 0 ? Floor((spec.CapacityKwh - stored) / (charge + rounding)) : long.MaxValue;
        long reserve = discharge > 0 ? Floor((stored - spec.ReserveFloorKwh) / (discharge + rounding)) : long.MaxValue;
        return Math.Min(full, reserve);
    }

    internal static long At(long now, long seconds) =>
        seconds >= long.MaxValue - now ? long.MaxValue : now + seconds;

    private static long Ceiling(double seconds) =>
        seconds >= long.MaxValue ? long.MaxValue : (long)Math.Ceiling(seconds);

    private static long Floor(double seconds) =>
        seconds >= long.MaxValue ? long.MaxValue : (long)Math.Floor(Math.Max(0, seconds));
}
