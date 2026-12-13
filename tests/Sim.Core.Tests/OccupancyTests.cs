using Shouldly;
using Sim.Core.Occupants;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.6's two statistical tests.
/// <para>
/// Deterministic, because the generator is a pure function and the seed is fixed - so these cannot
/// be flaky, and the bounds below are stated with their derivation rather than tuned until green.
/// The same property, and the same cost, as 1.5's statistical tests: one seed samples one path, so
/// the rows sweep several populations.
/// </para>
/// </summary>
[Trait("Category", "Statistical")]
public sealed class OccupancyStatisticalTests
{
    private const ulong Seed = 0x0CC0_1234_5678_9ABCUL;
    private const int Offset = -8 * 3600;
    private const int Homes = 4_000;

    /// <summary>
    /// <c>PLAN.md</c> 1.6 statistical: "arrival/departure time distributions match their targets."
    /// </summary>
    [Theory]
    [InlineData(HouseholdSchedule.NineToFive)]
    [InlineData(HouseholdSchedule.ShiftWork)]
    public void Departure_and_return_times_match_their_targets(HouseholdSchedule schedule)
    {
        OccupancyProfile profile = OccupancyProfile.For(schedule);
        profile.Validate();
        profile.AwayDuringDay.ShouldBeTrue("this test only means anything for a household that leaves");

        double departureSum = 0.0;
        double departureSquares = 0.0;
        double returnSum = 0.0;
        double returnSquares = 0.0;
        int inverted = 0;

        for (uint home = 0; home < Homes; home++)
        {
            int departure = Occupancy.DepartureSecond(Seed, home, profile, localDay: 100);
            int back = Occupancy.ReturnSecond(Seed, home, profile, localDay: 100);

            departure.ShouldBeInRange(0, Occupancy.SecondsPerDay - 1);
            back.ShouldBeInRange(0, Occupancy.SecondsPerDay - 1);

            if (back <= departure)
            {
                inverted++;
            }

            departureSum += departure;
            departureSquares += (double)departure * departure;
            returnSum += back;
            returnSquares += (double)back * back;
        }

        // Nobody may return before they left - the ordering every occupancy comparison depends on.
        inverted.ShouldBe(0, "a household returned before it departed");

        double departureMean = departureSum / Homes;
        double departureSd = Math.Sqrt((departureSquares / Homes) - (departureMean * departureMean));
        double returnMean = returnSum / Homes;
        double returnSd = Math.Sqrt((returnSquares / Homes) - (returnMean * returnMean));

        // Standard error of the mean is spread/sqrt(n); 4 standard errors for a 4,000-home sample
        // with a 1,800 s spread is about 114 s.
        double departureTolerance = 4.0 * profile.DepartureSpreadSeconds / Math.Sqrt(Homes);
        Math.Abs(departureMean - profile.DepartureMeanSecondOfDay).ShouldBeLessThan(
            Math.Max(departureTolerance, 60.0),
            $"mean departure {departureMean:F0} s against target {profile.DepartureMeanSecondOfDay}");

        double returnTolerance = 4.0 * profile.ReturnSpreadSeconds / Math.Sqrt(Homes);
        Math.Abs(returnMean - profile.ReturnMeanSecondOfDay).ShouldBeLessThan(
            Math.Max(returnTolerance, 60.0),
            $"mean return {returnMean:F0} s against target {profile.ReturnMeanSecondOfDay}");

        // The spread must be real, not just the mean. A model that returned the mean for every
        // home would pass both checks above and would make a whole city's load step at once.
        departureSd.ShouldBeInRange(
            profile.DepartureSpreadSeconds * 0.9,
            profile.DepartureSpreadSeconds * 1.1,
            $"departure spread {departureSd:F0} s against target {profile.DepartureSpreadSeconds}");
        returnSd.ShouldBeInRange(
            profile.ReturnSpreadSeconds * 0.9,
            profile.ReturnSpreadSeconds * 1.1,
            $"return spread {returnSd:F0} s against target {profile.ReturnSpreadSeconds}");
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.6 statistical: "across a large population, override and opt-out rates match
    /// the configured curves."
    /// </summary>
    [Theory]
    [InlineData(0.5)]
    [InlineData(1.5)]
    [InlineData(3.0)]
    [InlineData(5.0)]
    public void Override_and_opt_out_rates_match_the_configured_curves(double discomfortC)
    {
        // Work-from-home, so every household is occupied and the rate is not diluted by absences -
        // which are tested separately.
        OccupancyProfile profile = OccupancyProfile.WorkFromHome;

        const double EventSeconds = 120 * 60;
        double expectedOverride = Occupancy.OverrideProbability(discomfortC, profile);
        double expectedOptOut = Occupancy.OptOutProbability(discomfortC, EventSeconds, profile);

        int overrides = 0;
        int optOuts = 0;
        int occupied = 0;

        // A fixed instant at midday, so nobody is on a scheduled outing.
        const long SimTime = (20 * 3600) + 1;

        for (uint home = 0; home < Homes; home++)
        {
            if (!Occupancy.IsHome(Seed, home, profile, SimTime, Offset))
            {
                continue;   // on vacation
            }

            occupied++;

            if (Occupancy.Overrides(Seed, home, profile, SimTime, Offset, discomfortC))
            {
                overrides++;
            }

            if (Occupancy.OptsOut(Seed, home, profile, SimTime, Offset, discomfortC, EventSeconds))
            {
                optOuts++;
            }
        }

        occupied.ShouldBeGreaterThan(
            Homes / 2, "most households should be at home on a midday in this profile");

        double observedOverride = (double)overrides / occupied;
        double observedOptOut = (double)optOuts / occupied;

        // Binomial standard error is sqrt(p(1-p)/n); four of those is the bound. Floored at 0.01
        // so the near-zero and near-one ends do not demand impossible precision.
        double overrideTolerance = Math.Max(
            0.01, 4.0 * Math.Sqrt(expectedOverride * (1 - expectedOverride) / occupied));
        double optOutTolerance = Math.Max(
            0.01, 4.0 * Math.Sqrt(expectedOptOut * (1 - expectedOptOut) / occupied));

        Math.Abs(observedOverride - expectedOverride).ShouldBeLessThan(
            overrideTolerance,
            $"override rate {observedOverride:P2} against curve {expectedOverride:P2}");

        Math.Abs(observedOptOut - expectedOptOut).ShouldBeLessThan(
            optOutTolerance,
            $"opt-out rate {observedOptOut:P2} against curve {expectedOptOut:P2}");
    }

    /// <summary>
    /// Vacation days must come out near the configured budget, and in blocks rather than scattered.
    /// Not a named <c>PLAN.md</c> test, but the budget is the only thing that makes "vacations and
    /// away periods" checkable, and a model that returned false always would satisfy every other
    /// occupancy assertion.
    /// </summary>
    [Theory]
    [InlineData(HouseholdSchedule.NineToFive)]
    [InlineData(HouseholdSchedule.Retired)]
    public void Vacation_days_match_the_budget_and_come_in_blocks(HouseholdSchedule schedule)
    {
        OccupancyProfile profile = OccupancyProfile.For(schedule);

        int totalDays = 0;
        int totalBlocks = 0;

        const int Sample = 400;

        for (uint home = 0; home < Sample; home++)
        {
            bool previous = false;
            int days = 0;

            for (int day = 0; day < Occupancy.VacationCycleDays; day++)
            {
                bool away = Occupancy.IsOnVacation(Seed, home, profile, day);

                if (away)
                {
                    days++;

                    if (!previous)
                    {
                        totalBlocks++;
                    }
                }

                previous = away;
            }

            totalDays += days;
        }

        double meanDays = (double)totalDays / Sample;
        double meanBlocks = (double)totalBlocks / Sample;

        // Blocks can overlap, so the realised total is at most the budget and should be close to
        // it. Asserting a band rather than equality because two blocks landing on each other
        // legitimately costs days.
        meanDays.ShouldBeInRange(
            profile.VacationDaysPerYear * 0.75,
            profile.VacationDaysPerYear,
            $"{schedule} averaged {meanDays:F1} vacation days against a budget of " +
            $"{profile.VacationDaysPerYear}");

        // Blocks, not scattered days: a fortnight budget should be one or two runs, never fourteen.
        meanBlocks.ShouldBeLessThan(
            meanDays / 2.0, $"{schedule} averaged {meanBlocks:F1} blocks over {meanDays:F1} days, " +
            "which looks scattered rather than blocked");
        meanBlocks.ShouldBeGreaterThan(0.5, "there should be some vacation");
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.6's metamorphic test.
/// </summary>
[Trait("Category", "Metamorphic")]
public sealed class OccupancyMetamorphicTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.6 metamorphic: "more discomfort never lowers the override probability."
    /// </summary>
    [Theory]
    [InlineData(HouseholdSchedule.NineToFive)]
    [InlineData(HouseholdSchedule.ShiftWork)]
    [InlineData(HouseholdSchedule.WorkFromHome)]
    [InlineData(HouseholdSchedule.Retired)]
    public void More_discomfort_never_lowers_the_override_probability(HouseholdSchedule schedule)
    {
        OccupancyProfile profile = OccupancyProfile.For(schedule);

        double previous = -1.0;

        foreach (double discomfort in new[] { 0.0, 0.25, 0.5, 1.0, 2.0, 3.0, 5.0, 8.0, 12.0 })
        {
            double probability = Occupancy.OverrideProbability(discomfort, profile);

            probability.ShouldBeInRange(0.0, 1.0);
            probability.ShouldBeGreaterThanOrEqualTo(
                previous, $"{schedule} lowered its override probability at {discomfort} C");

            previous = probability;
        }

        // STRICTNESS GUARD. Monotonicity alone is satisfied by a constant, which is how the COP
        // derate test in 1.3 and the battery capacity test in 1.4 both turned out to be blind. The
        // curve must actually respond: comfortable is unlikely to override, badly uncomfortable is
        // likely, and at exactly the household's tolerance it is a coin flip by construction.
        Occupancy.OverrideProbability(0.0, profile).ShouldBeLessThan(0.15);
        Occupancy.OverrideProbability(12.0, profile).ShouldBeGreaterThan(0.95);
        Occupancy.OverrideProbability(profile.DiscomfortToleranceC, profile)
            .ShouldBe(0.5, 1e-9, "the tolerance is the curve's midpoint by definition");
    }

    /// <summary>
    /// The opt-out curve must rise in <b>both</b> of its arguments. PLAN names discomfort for the
    /// override curve and "event length and discomfort" for opt-out, so both directions are
    /// asserted - a curve that ignored duration would satisfy the discomfort half alone.
    /// </summary>
    [Fact]
    public void Opt_out_rises_with_both_discomfort_and_event_length()
    {
        OccupancyProfile profile = OccupancyProfile.NineToFive;

        // Rising discomfort at a fixed duration.
        double previous = -1.0;
        foreach (double discomfort in new[] { 0.0, 1.0, 2.0, 4.0, 8.0 })
        {
            double p = Occupancy.OptOutProbability(discomfort, eventSeconds: 120 * 60, profile);
            p.ShouldBeGreaterThanOrEqualTo(previous);
            previous = p;
        }

        previous.ShouldBeGreaterThan(Occupancy.OptOutProbability(0.0, 120 * 60, profile));

        // Rising duration at a fixed discomfort.
        previous = -1.0;
        foreach (int seconds in new[] { 0, 30 * 60, 60 * 60, 120 * 60, 240 * 60 })
        {
            double p = Occupancy.OptOutProbability(discomfortC: 4.0, eventSeconds: seconds, profile);
            p.ShouldBeGreaterThanOrEqualTo(previous);
            previous = p;
        }

        // Both levers must bite, and a brief comfortable event must be near zero - the guard that
        // stops a constant satisfying both sweeps.
        previous.ShouldBeGreaterThan(Occupancy.OptOutProbability(4.0, 0.0, profile));
        previous.ShouldBeGreaterThan(0.2);
        Occupancy.OptOutProbability(0.0, 0.0, profile).ShouldBeLessThan(0.02);

        // And opting out must be rarer than overriding at the same discomfort: leaving the
        // programme is a bigger step than overriding one event.
        Occupancy.OptOutProbability(4.0, 120 * 60, profile).ShouldBeLessThan(
            Occupancy.OverrideProbability(4.0, profile));
    }
}
