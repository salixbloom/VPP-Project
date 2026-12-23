using Sim.Core.Random;

namespace Sim.Core.Occupants;

/// <summary>
/// Occupant behaviour - <c>PLAN.md</c> 1.6. When a household is home, how much heat and hot water it
/// uses, and how likely it is to override or opt out of a VPP event.
/// <para>
/// <b>Every value is a pure function of the coordinate tuple</b>, drawn through
/// <see cref="SimRandom"/> on the <see cref="DrawPurpose.OccupantEvent"/> and
/// <see cref="DrawPurpose.WaterDraw"/> purposes. There is no occupant state anywhere: today's
/// departure time is recomputed from (seed, home, day) whenever it is asked for, rather than drawn
/// once and remembered. That is what keeps decision 0008's guarantee intact through the occupant
/// layer - the engine may visit homes in any order, on any thread, and a snapshot does not have to
/// capture a schedule.
/// </para>
/// <para>
/// <b>Draw indices are constants, not magic numbers.</b> Decision 0008 names the hazard that two
/// uses sharing a draw index silently get the same value, which here would correlate a household's
/// departure time with its vacation dates. Each use has a named index below.
/// </para>
/// </summary>
public static class Occupancy
{
    /// <summary>Seconds in a day.</summary>
    public const int SecondsPerDay = 86_400;

    /// <summary>Days in each simulated vacation year.</summary>
    public const int VacationCycleDays = 365;

    // Draw indices. Distinct per use, per decision 0008.
    private const int DrawDeparture = 0;
    private const int DrawReturn = 1;
    private const int DrawVacationStart = 2;
    private const int DrawOverride = 3;
    private const int DrawOptOut = 4;
    private const int DrawHotWater = 5;

    /// <summary>Longest vacation block, days. Blocks are drawn between one and this.</summary>
    private const int MaxVacationBlockDays = 14;

    /// <summary>
    /// The local day number for a sim time - the coordinate every daily draw is keyed on.
    /// </summary>
    /// <param name="simTimeSeconds">Sim time (decision 0003).</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <returns>Days since the epoch in local time, which may be negative before it.</returns>
    public static long LocalDay(long simTimeSeconds, int utcOffsetSeconds)
    {
        long local = simTimeSeconds + utcOffsetSeconds;

        // Floor division, not truncation: C# integer division rounds towards zero, which would
        // make the day before the epoch share a day number with the day after it.
        return local >= 0
            ? local / SecondsPerDay
            : ((local + 1) / SecondsPerDay) - 1;
    }

    /// <summary>Local second of day, in <c>[0, 86400)</c>.</summary>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <returns>Second of day.</returns>
    public static int LocalSecondOfDay(long simTimeSeconds, int utcOffsetSeconds)
    {
        long local = simTimeSeconds + utcOffsetSeconds;
        return (int)(((local % SecondsPerDay) + SecondsPerDay) % SecondsPerDay);
    }

    /// <summary>
    /// Today's departure time for a household, drawn around its profile's mean.
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="localDay">Local day number.</param>
    /// <returns>
    /// Local second of day, clamped into the day. A household that is never away returns 0.
    /// </returns>
    public static int DepartureSecond(
        ulong seed, uint homeId, OccupancyProfile profile, long localDay)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.AwayDuringDay)
        {
            return 0;
        }

        return DrawTime(
            seed,
            homeId,
            localDay,
            DrawDeparture,
            profile.DepartureMeanSecondOfDay,
            profile.DepartureSpreadSeconds);
    }

    /// <summary>
    /// Today's return time for a household.
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="localDay">Local day number.</param>
    /// <returns>Local second of day. A household that is never away returns 0.</returns>
    public static int ReturnSecond(
        ulong seed, uint homeId, OccupancyProfile profile, long localDay)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.AwayDuringDay)
        {
            return 0;
        }

        return ReturnSecondAfterDeparture(
            seed, homeId, profile, localDay, DepartureSecond(seed, homeId, profile, localDay));
    }

    private static int ReturnSecondAfterDeparture(
        ulong seed, uint homeId, OccupancyProfile profile, long localDay, int departure)
    {
        int drawn = DrawTime(
            seed,
            homeId,
            localDay,
            DrawReturn,
            profile.ReturnMeanSecondOfDay,
            profile.ReturnSpreadSeconds);

        // A return drawn before the departure would invert the away window and make every
        // occupancy test meaningless. Pushed to at least an hour after leaving rather than
        // re-drawn, because re-drawing would make the number of draws depend on their values and
        // break the fixed-coordinate property (the same reason 1.5 rejected a ziggurat).
        return Math.Max(drawn, Math.Min(departure + 3600, SecondsPerDay - 1));
    }

    /// <summary>
    /// Whether a household is away overnight - <c>PLAN.md</c> 1.6's "vacations and away periods".
    /// <para>
    /// Vacations are <b>blocks</b>, not scattered days. A scattered day away is a day trip; an
    /// empty house for a fortnight is a different proposition for a VPP, because its thermostat can
    /// stay set back the whole time and its vehicle is not there at all. Modelling them as
    /// independent daily coin flips would produce the first and never the second.
    /// </para>
    /// <para>
    /// The block is derived from the home's id and the year rather than accumulated, so this stays
    /// a pure function: no state, and the answer for day 200 does not depend on having asked about
    /// day 199.
    /// </para>
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="localDay">Local day number.</param>
    /// <returns><c>true</c> if the household is away for the whole day.</returns>
    public static bool IsOnVacation(
        ulong seed, uint homeId, OccupancyProfile profile, long localDay)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.VacationDaysPerYear <= 0)
        {
            return false;
        }

        if (profile.VacationDaysPerYear >= VacationCycleDays)
        {
            return true;
        }

        // Which year of the cycle, and where in it. Floor division again so pre-epoch days behave.
        long year = localDay >= 0
            ? localDay / VacationCycleDays
            : ((localDay + 1) / VacationCycleDays) - 1;

        int dayOfYear = (int)(((localDay % VacationCycleDays) + VacationCycleDays)
            % VacationCycleDays);

        // Blocks of up to a fortnight, as many as the budget allows. The year is folded into the
        // time coordinate so a household takes different weeks each year.
        int remaining = profile.VacationDaysPerYear;
        int block = 0;

        while (remaining > 0)
        {
            int blockLength = Math.Min(remaining, MaxVacationBlockDays);

            long coordinate = (year * VacationCycleDays) + block;

            double unit = SimRandom.Uniform(
                seed, homeId, DrawPurpose.OccupantEvent, coordinate, DrawVacationStart);

            // Start anywhere in the year that leaves room for the block.
            int latestStart = VacationCycleDays - blockLength;
            int start = (int)(unit * (latestStart + 1));

            if (dayOfYear >= start && dayOfYear < start + blockLength)
            {
                return true;
            }

            remaining -= blockLength;
            block++;
        }

        return false;
    }

    /// <summary>
    /// Whether anyone is home at a given instant.
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <returns><c>true</c> if occupied.</returns>
    public static bool IsHome(
        ulong seed,
        uint homeId,
        OccupancyProfile profile,
        long simTimeSeconds,
        int utcOffsetSeconds)
    {
        ArgumentNullException.ThrowIfNull(profile);

        long day = LocalDay(simTimeSeconds, utcOffsetSeconds);

        if (IsOnVacation(seed, homeId, profile, day))
        {
            return false;
        }

        if (!profile.AwayDuringDay)
        {
            return true;
        }

        int secondOfDay = LocalSecondOfDay(simTimeSeconds, utcOffsetSeconds);
        int departure = DepartureSecond(seed, homeId, profile, day);
        if (secondOfDay < departure)
        {
            return true;
        }

        return secondOfDay >= ReturnSecondAfterDeparture(seed, homeId, profile, day, departure);
    }

    /// <summary>
    /// Heat added to the home by its occupants and their activity, kW - the internal-gain term
    /// 1.3's thermal model takes.
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <returns>Internal gain, kW, zero when nobody is home.</returns>
    public static float InternalGainKw(
        ulong seed,
        uint homeId,
        OccupancyProfile profile,
        long simTimeSeconds,
        int utcOffsetSeconds)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return IsHome(seed, homeId, profile, simTimeSeconds, utcOffsetSeconds)
            ? profile.OccupiedGainKw
            : 0f;
    }

    /// <summary>
    /// Heat drawn from the hot-water tank over one step, kWh.
    /// <para>
    /// Concentrated in two peaks - morning and evening - because that is when showers happen, and a
    /// flat draw would remove the recovery event that makes a water heater interesting to a VPP in
    /// the first place.
    /// </para>
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <param name="stepSeconds">Step length.</param>
    /// <returns>Heat drawn this step, kWh, never negative.</returns>
    public static double HotWaterDrawKwh(
        ulong seed,
        uint homeId,
        OccupancyProfile profile,
        long simTimeSeconds,
        int utcOffsetSeconds,
        double stepSeconds)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);

        return IsHome(seed, homeId, profile, simTimeSeconds, utcOffsetSeconds)
            ? OccupiedHotWaterDrawKwh(seed, homeId, profile, simTimeSeconds, utcOffsetSeconds, stepSeconds)
            : 0.0;
    }

    /// <summary>Computes the draw after the caller has established that the household is home.</summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <param name="stepSeconds">Step length.</param>
    /// <returns>Heat drawn this step, kWh.</returns>
    internal static double OccupiedHotWaterDrawKwh(
        ulong seed, uint homeId, OccupancyProfile profile, long simTimeSeconds,
        int utcOffsetSeconds, double stepSeconds)
    {
        int secondOfDay = LocalSecondOfDay(simTimeSeconds, utcOffsetSeconds);
        double hour = secondOfDay / 3600.0;

        // Two Gaussian humps: showers around 07:00, then dishes, laundry and baths around 20:30. The weights sum to roughly one over the day, so the
        // daily total lands near the profile's figure without a normalisation pass.
        double morning = Hump(hour, centre: 7.0, width: 1.2) * 0.45;
        double evening = Hump(hour, centre: 20.5, width: 1.4) * 0.55;
        double shareOfDayPerHour = morning + evening;

        double expectedKwh = profile.HotWaterDailyKwh * shareOfDayPerHour * (stepSeconds / 3600.0);

        // Draws are bursty, so the value is scattered rather than smooth. Bounded at zero: a
        // negative draw would add heat to the tank out of nowhere.
        float noise = SimRandom.UnitNoise(
            seed, homeId, DrawPurpose.WaterDraw, simTimeSeconds, DrawHotWater);

        return Math.Max(0.0, expectedKwh * (1.0 + (0.6 * noise)));
    }

    /// <summary>
    /// Probability that a household overrides a VPP event - <c>PLAN.md</c> 1.6's "override
    /// probability rises with discomfort".
    /// <para>
    /// A logistic in discomfort, centred on the household's tolerance: at exactly its tolerance the
    /// probability is one half, falling towards zero when comfortable and rising towards one when
    /// badly uncomfortable. <b>Monotone by construction</b>, which is what makes 1.6's metamorphic
    /// property a consequence of the shape rather than something to be checked and hoped for.
    /// </para>
    /// </summary>
    /// <param name="discomfortC">
    /// How far from setpoint the home is, °C. Treated as a magnitude - too hot and too cold are
    /// both discomfort - and negative values are clamped to zero.
    /// </param>
    /// <param name="profile">The household's profile, carrying its tolerance.</param>
    /// <returns>A probability in <c>[0, 1]</c>.</returns>
    public static double OverrideProbability(double discomfortC, OccupancyProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        double discomfort = Math.Max(0.0, discomfortC);

        // Steepness is tied to the tolerance so the curve has the same shape for every household,
        // just shifted: a household twice as tolerant needs twice the discomfort for the same
        // probability. A fixed steepness would make tolerant households implausibly indifferent.
        double steepness = 2.0 / profile.DiscomfortToleranceC;

        return Logistic(steepness * (discomfort - profile.DiscomfortToleranceC));
    }

    /// <summary>
    /// Probability that a household opts out of future events - <c>PLAN.md</c> 1.6's "opt-out
    /// probability rises with event length and discomfort".
    /// <para>
    /// Both terms matter and they are combined multiplicatively rather than added: a long event
    /// that caused no discomfort should not drive opt-out, and neither should a sharp but brief
    /// one. Adding them would let either alone produce an opt-out, which is not how people behave.
    /// </para>
    /// </summary>
    /// <param name="discomfortC">Discomfort magnitude, °C.</param>
    /// <param name="eventSeconds">How long the event has run, seconds.</param>
    /// <param name="profile">The household's profile.</param>
    /// <returns>A probability in <c>[0, 1]</c>.</returns>
    public static double OptOutProbability(
        double discomfortC, double eventSeconds, OccupancyProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        double discomfort = Math.Max(0.0, discomfortC);
        double seconds = Math.Max(0.0, eventSeconds);

        double discomfortTerm = Logistic(
            (2.0 / profile.DiscomfortToleranceC) * (discomfort - profile.DiscomfortToleranceC));

        double durationTerm = Logistic(
            (4.0 / profile.EventToleranceSeconds) * (seconds - profile.EventToleranceSeconds));

        // Scaled below the override probability: opting out of the programme is a bigger step than
        // overriding one event, so it should be rarer at the same discomfort.
        return 0.6 * discomfortTerm * durationTerm;
    }

    /// <summary>
    /// Whether a household actually overrides, given the event and a draw.
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <param name="discomfortC">Discomfort magnitude, °C.</param>
    /// <returns><c>true</c> if the household overrides.</returns>
    public static bool Overrides(
        ulong seed,
        uint homeId,
        OccupancyProfile profile,
        long simTimeSeconds,
        int utcOffsetSeconds,
        double discomfortC)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // An empty house does not complain. PLAN.md 1.6 asks for this explicitly as a unit test,
        // and it is also the single largest reason a VPP can lean on away households harder.
        if (!IsHome(seed, homeId, profile, simTimeSeconds, utcOffsetSeconds))
        {
            return false;
        }

        double probability = OverrideProbability(discomfortC, profile);

        return SimRandom.Uniform(
            seed, homeId, DrawPurpose.OccupantEvent, simTimeSeconds, DrawOverride) < probability;
    }

    /// <summary>
    /// Whether a household opts out, given the event and a draw.
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="profile">The household's profile.</param>
    /// <param name="simTimeSeconds">Sim time.</param>
    /// <param name="utcOffsetSeconds">Local offset from UTC.</param>
    /// <param name="discomfortC">Discomfort magnitude, °C.</param>
    /// <param name="eventSeconds">How long the event has run, seconds.</param>
    /// <returns><c>true</c> if the household opts out.</returns>
    public static bool OptsOut(
        ulong seed,
        uint homeId,
        OccupancyProfile profile,
        long simTimeSeconds,
        int utcOffsetSeconds,
        double discomfortC,
        double eventSeconds)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!IsHome(seed, homeId, profile, simTimeSeconds, utcOffsetSeconds))
        {
            return false;
        }

        double probability = OptOutProbability(discomfortC, eventSeconds, profile);

        return SimRandom.Uniform(
            seed, homeId, DrawPurpose.OccupantEvent, simTimeSeconds, DrawOptOut) < probability;
    }

    /// <summary>The logistic function, <c>1 / (1 + exp(-x))</c>.</summary>
    /// <param name="x">Input.</param>
    /// <returns>A value in <c>(0, 1)</c>.</returns>
    private static double Logistic(double x) => 1.0 / (1.0 + Math.Exp(-x));

    /// <summary>A normalized Gaussian hump for shaping daily water draws.</summary>
    /// <param name="hour">Hour of day.</param>
    /// <param name="centre">Where the hump peaks.</param>
    /// <param name="width">Its standard deviation, hours.</param>
    /// <returns>A weight per hour.</returns>
    private static double Hump(double hour, double centre, double width)
    {
        double z = (hour - centre) / width;

        // Normalised so that integrating over the day gives roughly one, which is what lets the
        // daily total come out near the profile's figure without a second pass.
        return Math.Exp(-0.5 * z * z) / (width * Math.Sqrt(2.0 * Math.PI));
    }

    /// <summary>
    /// Draws a time of day around a mean, clamped into the day.
    /// </summary>
    /// <param name="seed">Scenario seed.</param>
    /// <param name="homeId">The home.</param>
    /// <param name="localDay">Local day number - the coordinate, so the value holds all day.</param>
    /// <param name="drawIndex">Which draw this is.</param>
    /// <param name="meanSecondOfDay">Target mean.</param>
    /// <param name="spreadSeconds">Standard deviation.</param>
    /// <returns>A second of day in <c>[0, 86400)</c>.</returns>
    private static int DrawTime(
        ulong seed,
        uint homeId,
        long localDay,
        int drawIndex,
        int meanSecondOfDay,
        double spreadSeconds)
    {
        if (spreadSeconds <= 0.0)
        {
            return meanSecondOfDay;
        }

        double offset = SimRandom.Normal(
            seed,
            homeId,
            DrawPurpose.OccupantEvent,
            localDay,
            drawIndex,
            mean: 0.0,
            standardDeviation: spreadSeconds);

        double time = meanSecondOfDay + offset;

        // Clamped rather than wrapped. A departure that wrapped past midnight would land before the
        // previous day's return and invert the away window; clamping keeps the ordering that every
        // comparison here depends on.
        //
        // The cost is NOT negligible in general, which an earlier version of this comment claimed:
        // clamping truncates a tail, so a mean within a few spreads of a boundary comes out biased.
        // At 0.67 spreads it shifted a realised mean by 396 s. OccupancyProfile.Validate now
        // requires three spreads of clearance, so by the time a draw reaches here the bias is
        // below 0.1% and genuinely is rounding.
        return (int)Math.Clamp(time, 0.0, SecondsPerDay - 1);
    }
}
