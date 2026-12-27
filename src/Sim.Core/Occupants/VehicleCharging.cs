using Sim.Core.Devices;

namespace Sim.Core.Occupants;

/// <summary>What a household's charger does over one step.</summary>
/// <param name="PowerKw">Metered draw averaged over the step, kW.</param>
/// <param name="ResetNeedKwh">
/// The need a vehicle arriving in this step brings, kWh at the battery, or null when no session starts.
/// The caller stores it before counting down what this step delivers.
/// </param>
internal readonly record struct VehicleChargingStep(float PowerKw, double? ResetNeedKwh);

/// <summary>
/// Decides when a household's vehicle is plugged in, and so what its charger draws.
/// <para>
/// The session is derived rather than stored: the vehicle is plugged in from the household's
/// return until its next departure, and the need is a day's driving. The one piece of state is
/// the remaining need, which is reset on the step the vehicle arrives and counted down as it
/// charges - the arrival is detected by the return time falling inside this step rather than by
/// comparing against a previous occupancy flag, so it stays a function of sim time.
/// </para>
/// </summary>
internal static class VehicleCharging
{
    /// <summary>An EV charger's draw this step, from its vehicle's session.</summary>
    /// <param name="spec">The charger's nameplate parameters.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="remainingNeedKwh">Energy the vehicle still needs, kWh at the battery.</param>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home's external id.</param>
    /// <param name="simTime">Sim time at the start of the step.</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <param name="stepSeconds">Step length, seconds.</param>
    internal static VehicleChargingStep Step(
        EvChargerSpec spec,
        OccupancyProfile profile,
        double remainingNeedKwh,
        ulong seed,
        uint homeId,
        long simTime,
        int utcOffsetSeconds,
        int stepSeconds)
    {
        long day = Occupancy.LocalDay(simTime, utcOffsetSeconds);
        if (!profile.AwayDuringDay)
        {
            return default;
        }

        if (Occupancy.IsOnVacation(seed, homeId, profile, day))
        {
            // The car is away with the household.
            return default;
        }

        long dayStart = (day * Occupancy.SecondsPerDay) - utcOffsetSeconds;
        long departure = dayStart + Occupancy.DepartureSecond(seed, homeId, profile, day);
        long arrival;
        if (simTime < departure)
        {
            if (remainingNeedKwh <= 0.0 ||
                Occupancy.IsOnVacation(seed, homeId, profile, day - 1))
            {
                return default;
            }

            arrival = dayStart - Occupancy.SecondsPerDay +
                Occupancy.ReturnSecond(seed, homeId, profile, day - 1);
        }
        else
        {
            arrival = dayStart + Occupancy.ReturnSecond(seed, homeId, profile, day);
            if (arrival >= simTime + stepSeconds)
            {
                return default;
            }

            long nextDayStart = dayStart + Occupancy.SecondsPerDay;
            departure = Occupancy.IsOnVacation(seed, homeId, profile, day + 1)
                ? nextDayStart
                : nextDayStart + Occupancy.DepartureSecond(seed, homeId, profile, day + 1);
        }

        // An arrival opens a new session. The engine applies charging later, using final power.
        double? resetNeedKwh = arrival >= simTime ? profile.DailyDrivingKwh : null;

        long activeStart = Math.Max(simTime, arrival);
        long activeSeconds = Math.Min(simTime + stepSeconds, departure) - activeStart;
        EvSession session = new(arrival, departure, profile.DailyDrivingKwh);
        EvChargeResult result = EvCharger.Step(
            spec, session, resetNeedKwh ?? remainingNeedKwh, activeStart, activeSeconds);

        return new VehicleChargingStep((float)((double)result.PowerKw * activeSeconds / stepSeconds), resetNeedKwh);
    }
}
