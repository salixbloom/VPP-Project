using Shouldly;
using Sim.Core.Occupants;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.6's unit test, the occupancy mechanics it rests on, and every rejection path.
/// <para>
/// The rejection tests are written with the feature rather than after it. Three consecutive items
/// landed with branch coverage below where it should be because new guards had nothing exercising
/// them, and mutation has fallen three items running - so this file is budgeted up front rather
/// than added once a gate complains.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class OccupancyUnitTests
{
    private const ulong Seed = 0xFEED_BEEF_0000_0007UL;
    private const int Offset = -8 * 3600;

    /// <summary>
    /// <c>PLAN.md</c> 1.6 unit: "an away household generates no occupant-driven events."
    /// <para>
    /// Asserted for both ways of being away - out for the working day, and away on vacation -
    /// because they are different code paths and a model could easily honour one and not the other.
    /// </para>
    /// </summary>
    [Fact]
    public void An_away_household_generates_no_occupant_driven_events()
    {
        OccupancyProfile profile = OccupancyProfile.NineToFive;

        // Find a home and an instant where this household is out on its daily schedule.
        (uint home, long simTime) = FindInstant(profile, wantHome: false, viaVacation: false);

        Occupancy.IsHome(Seed, home, profile, simTime, Offset).ShouldBeFalse();

        // No internal gain, no hot water, no override, no opt-out - however uncomfortable the home
        // is and however long the event runs. An empty house does not complain.
        Occupancy.InternalGainKw(Seed, home, profile, simTime, Offset).ShouldBe(0f);
        Occupancy.HotWaterDrawKwh(Seed, home, profile, simTime, Offset, 60.0).ShouldBe(0.0);
        Occupancy.Overrides(Seed, home, profile, simTime, Offset, discomfortC: 20.0)
            .ShouldBeFalse("an empty house cannot override");
        Occupancy.OptsOut(Seed, home, profile, simTime, Offset, 20.0, eventSeconds: 600 * 60)
            .ShouldBeFalse("an empty house cannot opt out");

        // Same again for a household away on vacation - including a work-from-home one, which is
        // never out on a daily schedule, so vacation is the only way it can be absent.
        OccupancyProfile homebody = OccupancyProfile.WorkFromHome;
        (uint vacationHome, long vacationTime) =
            FindInstant(homebody, wantHome: false, viaVacation: true);

        Occupancy.IsHome(Seed, vacationHome, homebody, vacationTime, Offset).ShouldBeFalse();
        Occupancy.InternalGainKw(Seed, vacationHome, homebody, vacationTime, Offset).ShouldBe(0f);
        Occupancy.HotWaterDrawKwh(Seed, vacationHome, homebody, vacationTime, Offset, 60.0)
            .ShouldBe(0.0);
        Occupancy.Overrides(Seed, vacationHome, homebody, vacationTime, Offset, 20.0)
            .ShouldBeFalse();
        Occupancy.OptsOut(Seed, vacationHome, homebody, vacationTime, Offset, 20.0, 600 * 60)
            .ShouldBeFalse();
    }

    /// <summary>
    /// The complement, and the guard that stops the test above passing for a model where nobody is
    /// ever home: an occupied household must produce all of those things.
    /// </summary>
    [Fact]
    public void An_occupied_household_does_generate_events()
    {
        OccupancyProfile profile = OccupancyProfile.WorkFromHome;
        (uint home, long simTime) = FindInstant(profile, wantHome: true, viaVacation: false);

        Occupancy.IsHome(Seed, home, profile, simTime, Offset).ShouldBeTrue();
        Occupancy.InternalGainKw(Seed, home, profile, simTime, Offset)
            .ShouldBe(profile.OccupiedGainKw);

        // Severe discomfort must make an override near-certain for somebody who is actually there.
        Occupancy.OverrideProbability(20.0, profile).ShouldBeGreaterThan(0.99);

        // And hot water must be drawn at a peak hour. 07:00 local on the day found above.
        long morning = (Occupancy.LocalDay(simTime, Offset) * Occupancy.SecondsPerDay)
            + (7 * 3600) - Offset;

        double drawn = 0.0;
        for (int i = 0; i < 60; i++)
        {
            drawn += Occupancy.HotWaterDrawKwh(
                Seed, home, profile, morning + (i * 60), Offset, 60.0);
        }

        drawn.ShouldBeGreaterThan(0.0, "a household at home should draw hot water in the morning");
    }

    [Fact]
    public void Hot_water_over_a_day_lands_near_the_profile_figure()
    {
        OccupancyProfile profile = OccupancyProfile.WorkFromHome;

        // A home that is not on vacation, so the full daily draw happens.
        (uint home, long simTime) = FindInstant(profile, wantHome: true, viaVacation: false);
        long dayStart = (Occupancy.LocalDay(simTime, Offset) * Occupancy.SecondsPerDay) - Offset;

        double total = 0.0;
        for (int minute = 0; minute < 1440; minute++)
        {
            total += Occupancy.HotWaterDrawKwh(
                Seed, home, profile, dayStart + (minute * 60), Offset, 60.0);
        }

        // The two humps are normalised to integrate to roughly one over the day, and the noise is
        // zero-mean, so the total should land within a quarter of the target. A loose band on
        // purpose: this checks the shaping is not wildly off, and 1.13 owns calibration.
        total.ShouldBeInRange(
            profile.HotWaterDailyKwh * 0.75,
            profile.HotWaterDailyKwh * 1.25,
            $"daily hot water {total:F2} kWh against profile {profile.HotWaterDailyKwh}");
    }

    [Fact]
    public void Away_windows_are_consistent_through_the_day()
    {
        OccupancyProfile profile = OccupancyProfile.NineToFive;
        const uint Home = 4_321;
        const long Day = 250;

        int departure = Occupancy.DepartureSecond(Seed, Home, profile, Day);
        int back = Occupancy.ReturnSecond(Seed, Home, profile, Day);

        back.ShouldBeGreaterThan(departure);

        long dayStart = (Day * Occupancy.SecondsPerDay) - Offset;

        // Home before leaving, out in between, home again after returning. Sampled rather than
        // exhaustive, but at the boundaries exactly.
        Occupancy.IsHome(Seed, Home, profile, dayStart + departure - 1, Offset)
            .ShouldBeTrue("home one second before departure");
        Occupancy.IsHome(Seed, Home, profile, dayStart + departure, Offset)
            .ShouldBeFalse("out at the departure instant");
        Occupancy.IsHome(Seed, Home, profile, dayStart + back - 1, Offset)
            .ShouldBeFalse("still out one second before returning");
        Occupancy.IsHome(Seed, Home, profile, dayStart + back, Offset)
            .ShouldBeTrue("home at the return instant");
    }

    [Fact]
    public void A_households_times_are_stable_through_a_day_and_vary_between_days()
    {
        OccupancyProfile profile = OccupancyProfile.NineToFive;
        const uint Home = 99;

        // The same day must give the same answer however often it is asked - the draw is keyed on
        // the day, not the instant, so a schedule does not jitter from step to step.
        int first = Occupancy.DepartureSecond(Seed, Home, profile, localDay: 10);
        Occupancy.DepartureSecond(Seed, Home, profile, localDay: 10).ShouldBe(first);

        // But different days must differ, or the spread is per-home rather than per-day and every
        // home would leave at exactly the same time every morning of its life.
        int differences = 0;
        for (long day = 11; day < 40; day++)
        {
            if (Occupancy.DepartureSecond(Seed, Home, profile, day) != first)
            {
                differences++;
            }
        }

        differences.ShouldBeGreaterThan(25, "departure time should vary from day to day");
    }

    [Fact]
    public void Local_day_and_second_handle_pre_epoch_times()
    {
        // Floor division, not truncation: without it the day before the epoch shares a number with
        // the day after it, and every daily draw collides across that boundary.
        Occupancy.LocalDay(0, 0).ShouldBe(0);
        Occupancy.LocalDay(Occupancy.SecondsPerDay - 1, 0).ShouldBe(0);
        Occupancy.LocalDay(Occupancy.SecondsPerDay, 0).ShouldBe(1);
        Occupancy.LocalDay(-1, 0).ShouldBe(-1);
        Occupancy.LocalDay(-Occupancy.SecondsPerDay, 0).ShouldBe(-1);
        Occupancy.LocalDay(-Occupancy.SecondsPerDay - 1, 0).ShouldBe(-2);

        Occupancy.LocalSecondOfDay(0, 0).ShouldBe(0);
        Occupancy.LocalSecondOfDay(-1, 0).ShouldBe(Occupancy.SecondsPerDay - 1);
        Occupancy.LocalSecondOfDay(0, Offset).ShouldBe(16 * 3600);
    }

    [Fact]
    public void A_profile_with_no_vacation_budget_never_takes_one()
    {
        OccupancyProfile never = OccupancyProfile.NineToFive with { VacationDaysPerYear = 0 };
        never.Validate();

        for (long day = 0; day < 400; day++)
        {
            Occupancy.IsOnVacation(Seed, 7, never, day).ShouldBeFalse();
        }
    }

    [Fact]
    public void A_full_year_vacation_budget_keeps_the_household_away()
    {
        OccupancyProfile alwaysAway = OccupancyProfile.NineToFive with
        {
            VacationDaysPerYear = Occupancy.VacationCycleDays,
        };

        for (long day = -1; day <= Occupancy.VacationCycleDays; day++)
        {
            Occupancy.IsOnVacation(Seed, 7, alwaysAway, day).ShouldBeTrue();
        }
    }

    [Fact]
    public void Vacation_dates_are_redrawn_each_year()
    {
        OccupancyProfile profile = OccupancyProfile.NineToFive;
        const uint Home = 55;

        // Different years must give different weeks - the year is folded into the coordinate - but
        // the cycle length must be exactly a year, so day d and day d + 365 are the same point in
        // the pattern even though the drawn block differs.
        int sameDayDifferentYear = 0;
        for (int day = 0; day < 365; day++)
        {
            bool year0 = Occupancy.IsOnVacation(Seed, Home, profile, day);
            bool year1 = Occupancy.IsOnVacation(Seed, Home, profile, day + 365);

            if (year0 != year1)
            {
                sameDayDifferentYear++;
            }
        }

        sameDayDifferentYear.ShouldBeGreaterThan(
            0, "vacation weeks should move between years rather than being fixed forever");
    }

    [Fact]
    public void Profiles_reject_impossible_parameters()
    {
        OccupancyProfile baseline = OccupancyProfile.NineToFive;

        foreach (OccupancyProfile profile in OccupancyProfile.All)
        {
            profile.Validate();
        }

        // A zero tolerance makes the override curve a step; a negative one inverts it, which would
        // silently break the metamorphic property that more discomfort never lowers the override
        // probability.
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { DiscomfortToleranceC = 0f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { DiscomfortToleranceC = -1f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { EventToleranceSeconds = 0.0 }).Validate());

        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { DepartureMeanSecondOfDay = -1 }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { DepartureMeanSecondOfDay = Occupancy.SecondsPerDay }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { ReturnMeanSecondOfDay = Occupancy.SecondsPerDay }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { VacationDaysPerYear = -1 }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { VacationDaysPerYear = 400 }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { OccupiedGainKw = -1f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { HotWaterDailyKwh = -1.0 }).Validate());

        // A return before the departure would invert the away window.
        Should.Throw<ArgumentOutOfRangeException>(
            () => (baseline with { ReturnMeanSecondOfDay = 3600 }).Validate());
    }

    [Fact]
    public void A_mean_too_close_to_midnight_is_rejected()
    {
        // The guard that the shift-work profile needed twice. Draws are clamped into the day, so a
        // mean within three spreads of a boundary loses a tail and biases the realised mean - a
        // measurable artefact, not rounding.
        OccupancyProfile tooLate = OccupancyProfile.NineToFive with
        {
            ReturnMeanSecondOfDay = (23 * 3600) + 1800,
            ReturnSpreadSeconds = 2700,
        };

        ArgumentOutOfRangeException error =
            Should.Throw<ArgumentOutOfRangeException>(tooLate.Validate);
        error.Message.ShouldContain("standard deviations from a day boundary");

        OccupancyProfile tooEarly = OccupancyProfile.NineToFive with
        {
            DepartureMeanSecondOfDay = 1800,
            DepartureSpreadSeconds = 1800,
        };

        Should.Throw<ArgumentOutOfRangeException>(tooEarly.Validate);

        // A zero spread is exempt: a household with no variation cannot be biased by a clamp.
        OccupancyProfile exact = OccupancyProfile.NineToFive with
        {
            DepartureMeanSecondOfDay = 60,
            DepartureSpreadSeconds = 0,
        };

        exact.Validate();
    }

    [Fact]
    public void Null_profiles_and_bad_durations_are_rejected()
    {
        Should.Throw<ArgumentNullException>(
            () => Occupancy.DepartureSecond(Seed, 1, null!, 0));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.ReturnSecond(Seed, 1, null!, 0));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.IsOnVacation(Seed, 1, null!, 0));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.IsHome(Seed, 1, null!, 0, Offset));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.InternalGainKw(Seed, 1, null!, 0, Offset));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.HotWaterDrawKwh(Seed, 1, null!, 0, Offset, 60.0));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.OverrideProbability(1.0, null!));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.OptOutProbability(1.0, 10.0, null!));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.Overrides(Seed, 1, null!, 0, Offset, 1.0));
        Should.Throw<ArgumentNullException>(
            () => Occupancy.OptsOut(Seed, 1, null!, 0, Offset, 1.0, 10.0));

        Should.Throw<ArgumentOutOfRangeException>(() => Occupancy.HotWaterDrawKwh(
            Seed, 1, OccupancyProfile.NineToFive, 0, Offset, stepSeconds: 0.0));

        Should.Throw<ArgumentOutOfRangeException>(
            () => OccupancyProfile.For((HouseholdSchedule)99));
        Should.Throw<ArgumentOutOfRangeException>(
            () => OccupancyProfile.For((HouseholdSchedule)(-1)));
    }

    [Fact]
    public void Negative_discomfort_and_duration_are_treated_as_zero()
    {
        OccupancyProfile profile = OccupancyProfile.NineToFive;

        // Reachable from a controller that computes discomfort as a signed difference. Clamped
        // rather than rejected: a home that is more comfortable than its setpoint is a normal
        // state, not a caller error.
        Occupancy.OverrideProbability(-5.0, profile)
            .ShouldBe(Occupancy.OverrideProbability(0.0, profile));
        Occupancy.OptOutProbability(-5.0, -10.0, profile)
            .ShouldBe(Occupancy.OptOutProbability(0.0, 0.0, profile));
    }

    /// <summary>
    /// Finds a (home, sim time) where a household is in the wanted occupancy state.
    /// </summary>
    /// <param name="profile">The household's profile.</param>
    /// <param name="wantHome">Whether to find an occupied or an absent instant.</param>
    /// <param name="viaVacation">
    /// When absent, whether the absence must be a vacation rather than a daily outing.
    /// </param>
    /// <returns>A home id and sim time.</returns>
    private static (uint Home, long SimTime) FindInstant(
        OccupancyProfile profile, bool wantHome, bool viaVacation)
    {
        for (uint home = 0; home < 500; home++)
        {
            for (long day = 0; day < 60; day++)
            {
                bool onVacation = Occupancy.IsOnVacation(Seed, home, profile, day);

                if (viaVacation && !onVacation)
                {
                    continue;
                }

                if (!viaVacation && !wantHome && onVacation)
                {
                    continue;   // want a daily outing, not a vacation
                }

                // Midday, when a 9-to-5 household is out and a homebody is in.
                long simTime = (day * Occupancy.SecondsPerDay) + (12 * 3600) - Offset;

                if (Occupancy.IsHome(Seed, home, profile, simTime, Offset) == wantHome)
                {
                    return (home, simTime);
                }
            }
        }

        throw new InvalidOperationException(
            $"No instant found for {profile.Schedule} with wantHome={wantHome}, " +
            $"viaVacation={viaVacation}. The fixture search is too narrow or the model is wrong.");
    }
}
