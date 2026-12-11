using Shouldly;
using Sim.Core.Thermal;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.3's golden test: "a single home's 48-hour trajectory under a fixed weather trace
/// matches the stored CSV."
/// <para>
/// <b>The weather trace is defined here, not taken from <c>Sim.Weather</c>.</b> That project is
/// still empty and <c>PLAN.md</c> 1.8 owns the weather model; a golden test needs a <i>fixed</i>
/// input, not a modelled one, so a closed-form daily sinusoid is both sufficient and more stable
/// than anything 1.8 will produce. When 1.8 lands it should add its own golden against a real
/// trace rather than change this one - this file's job is to pin the <i>thermal</i> model, and a
/// golden whose input moves cannot do that.
/// </para>
/// <para>
/// <b>What a golden here actually protects.</b> Not correctness - the analytical, property and
/// metamorphic tests do that, and this file would happily pin a wrong trajectory. What it catches
/// is unintended <i>change</i>: a refactor of the step order, a parameter edited by accident, a
/// floating-point reassociation. So it is deliberately the last line of defence and not the first,
/// and the stored file was reviewed against the physical expectations asserted below before being
/// committed rather than accepted because it made the test pass.
/// </para>
/// </summary>
[Trait("Category", "Golden")]
public sealed class ThermalGoldenTests
{
    private const string GoldenName = "thermal-home-48h.csv";

    /// <summary>Step length. 60 s rather than 1 s: 48 hours at 1 s would be 172,800 rows.</summary>
    private const double StepSeconds = 60.0;

    /// <summary>Hours simulated.</summary>
    private const int Hours = 48;

    /// <summary>
    /// Sim time the run starts at: midnight local, given Spokane's standard-time offset. Chosen so
    /// the trajectory begins in the overnight setback and crosses every scheduled transition twice,
    /// which is what makes 48 hours worth storing rather than 24.
    /// </summary>
    private const long StartSecond = 8 * 3600;

    private static readonly string[] Headers =
        ["hour", "outdoorC", "indoorC", "hvacKw", "mode", "backup"];

    [Fact]
    public void A_homes_48_hour_trajectory_matches_the_stored_trace()
    {
        (IReadOnlyList<IReadOnlyList<double>> rows, Summary summary) = RunTrajectory();

        rows.Count.ShouldBe(Hours, "one row per simulated hour");

        // Physical sanity FIRST, so that a regenerated golden cannot quietly enshrine nonsense.
        // These are the same expectations a reviewer would apply by eye, written down.
        summary.MinIndoorC.ShouldBeGreaterThan(
            12.0f, "the home should never approach outdoor temperature with heating available");
        summary.MaxIndoorC.ShouldBeLessThan(27.0f, "the home should not run away upwards");

        // The comfort MAXIMUM, not the minimum. A comfort window's minimum is necessarily the
        // instant it opens, while the home is still at setback temperature - asserting on it would
        // be a statement about the setback, not about comfort. This is the correction the first
        // version of this test needed; it asserted ComfortMinC > 19 and failed, which is what sent
        // me to read the trace and find the recovery bug the droop second stage now fixes.
        summary.ComfortMaxC.ShouldBeGreaterThan(
            19.5f, "the home should reach its comfort setpoint during comfort windows");
        summary.ComfortMaxC.ShouldBeLessThan(
            21.0f, "the home should not overshoot its heating band");
        summary.SetbackMinC.ShouldBeLessThan(
            summary.ComfortMaxC, "the setback windows should actually be cooler than comfort");

        // Backup must engage somewhere over a -11 C night followed by a morning recovery, or the
        // second stage is not being exercised by this trace at all and the trace is a weaker
        // golden than it looks.
        summary.BackupSteps.ShouldBeGreaterThan(
            0, "the morning setback recovery should bring in the second stage");
        summary.BackupSteps.ShouldBeLessThan(
            summary.TotalSteps / 2, "backup running half the time would mean it never cuts out");

        summary.ElectricalKwh.ShouldBeGreaterThan(5.0, "48 winter hours should cost real energy");

        GoldenFile.ShouldMatchGoldenTrace(
            GoldenName,
            Headers,
            rows,
            // The trace is stored with full round-trip precision, so this is tight. It is not zero
            // because the same arithmetic can reassociate differently across platforms, and CI runs
            // on Linux while this is developed on Windows.
            relative: 1e-6,
            absolute: 1e-6);
    }

    /// <summary>
    /// Regenerates the stored trace. <b>Skipped by default and never run in CI</b>: a golden that
    /// regenerates itself when it fails is not a golden at all, which is the behaviour
    /// <see cref="GoldenFile.ReadGolden"/> refuses to provide. Remove the Skip locally, run it,
    /// read the diff, and commit only if the change is one you meant.
    /// </summary>
    [Fact(Skip = "Regenerates the golden file. Run deliberately and review the diff.")]
    public void Regenerate_the_stored_trace()
    {
        (IReadOnlyList<IReadOnlyList<double>> rows, _) = RunTrajectory();

        // Writes into the OUTPUT directory, because that is what PathFor resolves. Copy it back
        // over tests/Sim.Core.Tests/GoldenFiles/ by hand - deliberately manual, so regenerating is
        // a decision with a diff attached rather than a side effect.
        GoldenFile.WriteGolden(GoldenName, GoldenFile.FormatCsv(Headers, rows));
    }

    /// <summary>
    /// Outdoor temperature as a fixed closed-form daily cycle: a cold Spokane winter day, mean
    /// -4 °C with a 7 °C swing, coldest around 06:00 local and warmest around 16:00.
    /// </summary>
    /// <param name="simTimeSeconds">Sim time, seconds.</param>
    /// <returns>Outdoor temperature, °C.</returns>
    private static float OutdoorC(long simTimeSeconds)
    {
        const double MeanC = -4.0;
        const double AmplitudeC = 7.0;

        int secondOfDay = ThermostatSchedule.LocalSecondOfDay(
            simTimeSeconds, HomeRun.SpokaneOffsetSeconds);

        // Phase set so the minimum lands at 06:00: cos is -1 at pi, so shift by 6 hours.
        double phase = 2.0 * Math.PI * ((secondOfDay / 3600.0) - 6.0) / 24.0;
        return (float)(MeanC - (AmplitudeC * Math.Cos(phase)));
    }

    private static (IReadOnlyList<IReadOnlyList<double>> Rows, Summary Summary) RunTrajectory()
    {
        // The standard heat pump, because it is the archetype where the most can go wrong: a
        // capacity derate, a COP derate, backup engagement and a setback recovery all show up in
        // one trace. A gas furnace would pin a far less informative trajectory.
        HomeArchetype archetype = HomeArchetype.StandardHeatPump;

        float indoorC = 18.0f;
        HvacMode mode = HvacMode.Off;

        List<IReadOnlyList<double>> rows = [];

        float minIndoor = float.MaxValue;
        float maxIndoor = float.MinValue;
        float comfortMax = float.MinValue;
        float setbackMin = float.MaxValue;
        double electricalKwh = 0.0;
        int backupSteps = 0;
        int totalSteps = 0;

        int stepsPerHour = (int)(3600.0 / StepSeconds);

        for (int hour = 0; hour < Hours; hour++)
        {
            float lastHvacKw = 0.0f;
            HvacMode lastMode = mode;
            bool lastBackup = false;

            for (int step = 0; step < stepsPerHour; step++)
            {
                long simTime =
                    StartSecond + (long)(((hour * stepsPerHour) + step) * StepSeconds);

                HomeThermalResult result = HomeThermalStep.Step(
                    archetype,
                    indoorC,
                    mode,
                    OutdoorC(simTime),
                    internalGainKw: 0.3f,          // a modest constant baseline; 1.6 owns the real thing
                    simTime,
                    HomeRun.SpokaneOffsetSeconds,
                    StepSeconds);

                indoorC = result.IndoorC;
                mode = result.Mode;
                lastHvacKw = result.Hvac.ElectricalKw;
                lastMode = result.Mode;
                lastBackup = result.Hvac.BackupActive;

                electricalKwh += result.Hvac.ElectricalKw * StepSeconds / 3600.0;

                minIndoor = Math.Min(minIndoor, indoorC);
                maxIndoor = Math.Max(maxIndoor, indoorC);

                SetpointWindow setpoints = archetype.Schedule.At(
                    simTime, HomeRun.SpokaneOffsetSeconds);

                // Comfort windows are the ones asking for 20 C; the setbacks ask for 17.2 C.
                if (setpoints.HeatingC > 19.0f)
                {
                    comfortMax = Math.Max(comfortMax, indoorC);
                }
                else
                {
                    setbackMin = Math.Min(setbackMin, indoorC);
                }

                totalSteps++;
                if (result.Hvac.BackupActive)
                {
                    backupSteps++;
                }
            }

            long hourEnd = StartSecond + (long)((hour + 1) * 3600);

            rows.Add(
            [
                hour,
                Math.Round(OutdoorC(hourEnd - 1), 6),
                Math.Round(indoorC, 6),
                Math.Round(lastHvacKw, 6),
                (double)(int)lastMode,
                lastBackup ? 1.0 : 0.0,
            ]);
        }

        return (
            rows,
            new Summary(
                minIndoor,
                maxIndoor,
                comfortMax,
                setbackMin,
                electricalKwh,
                backupSteps,
                totalSteps));
    }

    private sealed record Summary(
        float MinIndoorC,
        float MaxIndoorC,
        float ComfortMaxC,
        float SetbackMinC,
        double ElectricalKwh,
        int BackupSteps,
        int TotalSteps);
}
