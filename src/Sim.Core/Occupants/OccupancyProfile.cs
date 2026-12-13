namespace Sim.Core.Occupants;

/// <summary>
/// A household's behavioural parameters: when it leaves and returns, how often it is away for
/// longer, and how readily it overrides a VPP event.
/// <para>
/// Per schedule type rather than per home, for the same reason <c>HomeArchetype</c> is per
/// archetype: a handful of behavioural classes across a million homes, with the per-home variation
/// coming from the generator rather than from a million stored records.
/// </para>
/// </summary>
/// <param name="Schedule">Which schedule type this describes.</param>
/// <param name="DepartureMeanSecondOfDay">
/// Mean local departure time. Ignored when <paramref name="AwayDuringDay"/> is false.
/// </param>
/// <param name="DepartureSpreadSeconds">
/// Standard deviation of departure time. Real households are not punctual, and the spread is what
/// stops a whole city's load stepping at the same instant - an artefact that would make every
/// aggregate look like a square wave.
/// </param>
/// <param name="ReturnMeanSecondOfDay">Mean local return time.</param>
/// <param name="ReturnSpreadSeconds">Standard deviation of return time.</param>
/// <param name="AwayDuringDay">
/// Whether this household vacates on a normal day at all. False for work-from-home and retired,
/// which is what makes <c>PLAN.md</c> 1.6's "an away household generates no occupant-driven events"
/// test distinguishable from "nobody is ever away".
/// </param>
/// <param name="VacationDaysPerYear">
/// Days per year the household is away overnight. Taken in blocks rather than scattered, because a
/// scattered day is a day trip and an empty house for a fortnight is a different thing to a VPP:
/// its thermostat can be set back the whole time and its EV is not there at all.
/// </param>
/// <param name="OccupiedGainKw">
/// Heat added to the home by people and their activity while present, kW. Feeds 1.3's thermal
/// model, where it is the term that makes an occupied home need less heat than an empty one.
/// </param>
/// <param name="HotWaterDailyKwh">
/// Heat drawn from the tank per day, kWh, when the household is home. Shaped over the day by
/// <see cref="Occupancy.HotWaterDrawKwh"/>.
/// </param>
/// <param name="DiscomfortToleranceC">
/// How far from setpoint this household tolerates before it is likely to override, °C. The midpoint
/// of the override curve: at exactly this much discomfort the override probability is one half.
/// </param>
/// <param name="EventToleranceSeconds">
/// How long an event this household tolerates before opt-out becomes likely, seconds. The midpoint
/// of the opt-out curve's duration term.
/// </param>
/// <param name="DailyDrivingKwh">
/// Energy a vehicle needs to replace after a scheduled trip, kWh at the battery.
/// </param>
public sealed record OccupancyProfile(
    HouseholdSchedule Schedule,
    int DepartureMeanSecondOfDay,
    double DepartureSpreadSeconds,
    int ReturnMeanSecondOfDay,
    double ReturnSpreadSeconds,
    bool AwayDuringDay,
    int VacationDaysPerYear,
    float OccupiedGainKw,
    double HotWaterDailyKwh,
    float DiscomfortToleranceC,
    double EventToleranceSeconds,
    double DailyDrivingKwh = 10.0)
{
    /// <summary>
    /// Out at 08:00, back at 17:30, with half an hour of spread either side.
    /// </summary>
    public static OccupancyProfile NineToFive { get; } = new(
        HouseholdSchedule.NineToFive,
        DepartureMeanSecondOfDay: 8 * 3600,
        DepartureSpreadSeconds: 1800,
        ReturnMeanSecondOfDay: (17 * 3600) + 1800,
        ReturnSpreadSeconds: 2700,
        AwayDuringDay: true,
        VacationDaysPerYear: 14,
        OccupiedGainKw: 0.35f,
        HotWaterDailyKwh: 7.0,
        DiscomfortToleranceC: 2.0f,
        EventToleranceSeconds: 90 * 60,
        DailyDrivingKwh: 11.0);

    /// <summary>
    /// Out at 14:00 and back at 21:45, spanning the evening peak. This profile represents a shift
    /// that ends on the same local day. Overnight shifts require a schedule that wraps midnight.
    /// </summary>
    public static OccupancyProfile ShiftWork { get; } = new(
        HouseholdSchedule.ShiftWork,
        DepartureMeanSecondOfDay: 14 * 3600,
        DepartureSpreadSeconds: 2400,

        ReturnMeanSecondOfDay: (21 * 3600) + 2700,
        ReturnSpreadSeconds: 2400,
        AwayDuringDay: true,
        VacationDaysPerYear: 10,
        OccupiedGainKw: 0.35f,
        HotWaterDailyKwh: 7.5,
        DiscomfortToleranceC: 2.2f,
        EventToleranceSeconds: 100 * 60,
        DailyDrivingKwh: 12.5);

    /// <summary>
    /// Home all day. Higher occupied gain and more hot water, and far less setback opportunity.
    /// </summary>
    public static OccupancyProfile WorkFromHome { get; } = new(
        HouseholdSchedule.WorkFromHome,
        DepartureMeanSecondOfDay: 0,
        DepartureSpreadSeconds: 0,
        ReturnMeanSecondOfDay: 0,
        ReturnSpreadSeconds: 0,
        AwayDuringDay: false,
        VacationDaysPerYear: 12,
        OccupiedGainKw: 0.55f,
        HotWaterDailyKwh: 8.5,
        DiscomfortToleranceC: 1.5f,
        EventToleranceSeconds: 60 * 60,
        DailyDrivingKwh: 0.0);

    /// <summary>
    /// Home all day, lower activity, and the tightest comfort expectations - so the readiest to
    /// override, which is the point of modelling it separately from work-from-home.
    /// </summary>
    public static OccupancyProfile Retired { get; } = new(
        HouseholdSchedule.Retired,
        DepartureMeanSecondOfDay: 0,
        DepartureSpreadSeconds: 0,
        ReturnMeanSecondOfDay: 0,
        ReturnSpreadSeconds: 0,
        AwayDuringDay: false,
        VacationDaysPerYear: 21,
        OccupiedGainKw: 0.40f,
        HotWaterDailyKwh: 6.5,
        DiscomfortToleranceC: 1.2f,
        EventToleranceSeconds: 45 * 60,
        DailyDrivingKwh: 0.0);

    /// <summary>
    /// Every profile, in <see cref="HouseholdSchedule"/> order. The order is a contract, like
    /// <c>HomeArchetype.All</c>'s: a stored schedule index refers to a position here.
    /// </summary>
    public static ReadOnlySpan<OccupancyProfile> All => AllProfiles;

    private static readonly OccupancyProfile[] AllProfiles =
        [NineToFive, ShiftWork, WorkFromHome, Retired];

    /// <summary>The profile for a schedule type.</summary>
    /// <param name="schedule">The schedule type.</param>
    /// <returns>Its profile.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The schedule type is unknown.</exception>
    public static OccupancyProfile For(HouseholdSchedule schedule)
    {
        int index = (int)schedule;

        if (index < 0 || index >= AllProfiles.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(schedule), schedule, "Unknown household schedule.");
        }

        return AllProfiles[index];
    }

    /// <summary>Throws if any parameter is outside its physical or logical range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is invalid.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(DepartureMeanSecondOfDay);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(
            DepartureMeanSecondOfDay, Occupancy.SecondsPerDay);
        ArgumentOutOfRangeException.ThrowIfNegative(ReturnMeanSecondOfDay);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(
            ReturnMeanSecondOfDay, Occupancy.SecondsPerDay);

        ArgumentOutOfRangeException.ThrowIfNegative(DepartureSpreadSeconds);
        ArgumentOutOfRangeException.ThrowIfNegative(ReturnSpreadSeconds);
        ArgumentOutOfRangeException.ThrowIfNegative(VacationDaysPerYear);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(VacationDaysPerYear, 365);
        ArgumentOutOfRangeException.ThrowIfNegative(OccupiedGainKw);
        ArgumentOutOfRangeException.ThrowIfNegative(HotWaterDailyKwh);
        ArgumentOutOfRangeException.ThrowIfNegative(DailyDrivingKwh);

        // A zero tolerance would make the override curve a step function, and a negative one would
        // invert it - which would silently break the metamorphic property that more discomfort
        // never lowers the override probability.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(DiscomfortToleranceC);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(EventToleranceSeconds);

        if (AwayDuringDay)
        {
            // Draws are clamped into the day, so a mean within a few spreads of either boundary
            // loses one tail and biases the realised mean. Three standard deviations leaves about
            // 0.1% clamped, which is negligible; closer than that is a measurable artefact rather
            // than rounding. Found the hard way: the first ShiftWork profile sat 0.67 spreads from
            // midnight and its mean came out 396 s early.
            ValidateDistanceFromMidnight(
                DepartureMeanSecondOfDay, DepartureSpreadSeconds, nameof(DepartureSpreadSeconds));
            ValidateDistanceFromMidnight(
                ReturnMeanSecondOfDay, ReturnSpreadSeconds, nameof(ReturnSpreadSeconds));
        }

        if (AwayDuringDay && ReturnMeanSecondOfDay <= DepartureMeanSecondOfDay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReturnMeanSecondOfDay),
                ReturnMeanSecondOfDay,
                "A household that leaves must return later the same day. An overnight shift that " +
                "returns after midnight needs its own representation rather than a wrapped time, " +
                "because every away-window comparison here assumes departure precedes return.");
        }
    }

    /// <summary>
    /// Rejects a mean that sits close enough to midnight for the day clamp to bias it.
    /// </summary>
    /// <param name="meanSecondOfDay">The target mean.</param>
    /// <param name="spreadSeconds">Its standard deviation.</param>
    /// <param name="parameterName">Which spread is being checked, for the message.</param>
    /// <exception cref="ArgumentOutOfRangeException">The mean is too close to a boundary.</exception>
    private static void ValidateDistanceFromMidnight(
        int meanSecondOfDay, double spreadSeconds, string parameterName)
    {
        if (spreadSeconds <= 0.0)
        {
            return;
        }

        const double RequiredSpreads = 3.0;

        double toStart = meanSecondOfDay / spreadSeconds;
        double toEnd = (Occupancy.SecondsPerDay - meanSecondOfDay) / spreadSeconds;

        if (toStart < RequiredSpreads || toEnd < RequiredSpreads)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                spreadSeconds,
                $"A mean of {meanSecondOfDay} s with a spread of {spreadSeconds} s sits " +
                $"{Math.Min(toStart, toEnd):F2} standard deviations from a day boundary. Draws " +
                $"are clamped into the day, so fewer than {RequiredSpreads} spreads of clearance " +
                "truncates a tail and biases the realised mean - which is a measurable artefact, " +
                "not rounding. Move the mean, narrow the spread, or represent the crossing " +
                "explicitly.");
        }
    }
}
