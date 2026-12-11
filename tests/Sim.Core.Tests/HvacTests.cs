using Shouldly;
using Sim.Core.Thermal;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// Shared machinery for the HVAC tests: a single home run forward for a while, which is the only
/// way most of 1.3's remaining properties are observable - they are statements about a closed loop
/// over time, not about one call.
/// </summary>
internal static class HomeRun
{
    /// <summary>Spokane standard time.</summary>
    internal const int SpokaneOffsetSeconds = -8 * 3600;

    /// <summary>What one run produced.</summary>
    /// <param name="MinIndoorC">Lowest indoor temperature seen after the settling period.</param>
    /// <param name="MaxIndoorC">Highest indoor temperature seen after the settling period.</param>
    /// <param name="ElectricalKwh">Total HVAC electrical energy.</param>
    /// <param name="ThermalKwhMagnitude">Total absolute heat moved, for sanity checks.</param>
    /// <param name="BackupSteps">Steps on which resistance backup contributed.</param>
    /// <param name="HeatingSteps">Steps spent calling for heat.</param>
    /// <param name="Trace">Indoor temperature at each recorded interval.</param>
    internal sealed record Result(
        float MinIndoorC,
        float MaxIndoorC,
        double ElectricalKwh,
        double ThermalKwhMagnitude,
        int BackupSteps,
        int HeatingSteps,
        IReadOnlyList<float> Trace);

    /// <summary>
    /// Runs a home at a constant outdoor temperature.
    /// </summary>
    /// <param name="archetype">The home.</param>
    /// <param name="outdoorC">Constant outdoor temperature, °C.</param>
    /// <param name="startIndoorC">Initial indoor temperature, °C.</param>
    /// <param name="hours">How long to run.</param>
    /// <param name="settleHours">
    /// Leading hours excluded from the min/max envelope. A home started away from its band is
    /// outside it until it arrives, and counting that would make the deadband test assert
    /// something about the initial condition rather than about the controller.
    /// </param>
    /// <param name="internalGainKw">Constant internal gains, kW.</param>
    /// <param name="startSecond">Sim time to start at.</param>
    /// <param name="stepSeconds">Step length.</param>
    /// <param name="traceEverySeconds">Interval at which to record indoor temperature; 0 records nothing.</param>
    /// <returns>The run's summary.</returns>
    internal static Result Run(
        HomeArchetype archetype,
        float outdoorC,
        float startIndoorC,
        double hours,
        double settleHours = 0.0,
        float internalGainKw = 0.0f,
        long startSecond = 0,
        double stepSeconds = 1.0,
        int traceEverySeconds = 0)
    {
        int steps = (int)Math.Round(hours * 3600.0 / stepSeconds);
        int settleSteps = (int)Math.Round(settleHours * 3600.0 / stepSeconds);

        float indoorC = startIndoorC;
        HvacMode mode = HvacMode.Off;

        float min = float.MaxValue;
        float max = float.MinValue;
        double electricalKwh = 0.0;
        double thermalKwh = 0.0;
        int backupSteps = 0;
        int heatingSteps = 0;
        List<float> trace = [];

        for (int i = 0; i < steps; i++)
        {
            long simTime = startSecond + (long)(i * stepSeconds);

            HomeThermalResult result = HomeThermalStep.Step(
                archetype,
                indoorC,
                mode,
                outdoorC,
                internalGainKw,
                simTime,
                SpokaneOffsetSeconds,
                stepSeconds);

            indoorC = result.IndoorC;
            mode = result.Mode;

            // Energy accumulates in double, per decision 0007: a 48-hour run at 1 s steps is
            // 172,800 additions, and float would lose the tail of the sum.
            electricalKwh += result.Hvac.ElectricalKw * stepSeconds / 3600.0;
            thermalKwh += Math.Abs(result.Hvac.ThermalKw) * stepSeconds / 3600.0;

            if (result.Hvac.BackupActive)
            {
                backupSteps++;
            }

            if (mode == HvacMode.Heating)
            {
                heatingSteps++;
            }

            if (i >= settleSteps)
            {
                min = Math.Min(min, indoorC);
                max = Math.Max(max, indoorC);
            }

            if (traceEverySeconds > 0 && (long)((i + 1) * stepSeconds) % traceEverySeconds == 0)
            {
                trace.Add(indoorC);
            }
        }

        return new Result(min, max, electricalKwh, thermalKwh, backupSteps, heatingSteps, trace);
    }

    /// <summary>A schedule with no setbacks, for tests about the band rather than about schedules.</summary>
    internal static ThermostatSchedule Flat(float heatingC, float coolingC) =>
        new(new SetpointWindow(0, heatingC, coolingC));
}

/// <summary>
/// <c>PLAN.md</c> 1.3's two HVAC unit tests.
/// </summary>
[Trait("Category", "Unit")]
public sealed class HvacUnitTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.3 unit: "thermostat holds temperature within its deadband in steady
    /// weather."
    /// </summary>
    [Theory]
    [InlineData("older-gas")]
    [InlineData("electric-resistance")]
    [InlineData("standard-heat-pump")]
    [InlineData("cold-climate-heat-pump")]
    public void The_thermostat_holds_the_home_within_its_deadband(string archetypeName)
    {
        HomeArchetype baseArchetype = ByName(archetypeName);

        // A flat schedule, because a setback is a deliberate excursion out of the comfort band and
        // this test is about the controller holding a band, not about schedules.
        const float HeatingC = 20.0f;
        const float CoolingC = 24.0f;
        HomeArchetype archetype = baseArchetype with
        {
            Schedule = HomeRun.Flat(HeatingC, CoolingC),
        };

        // 0 C outdoors: cold enough to need heat continuously, warm enough that every archetype
        // can keep up, so the band is held by cycling rather than by running out of capacity.
        HomeRun.Result run = HomeRun.Run(
            archetype, outdoorC: 0.0f, startIndoorC: HeatingC, hours: 12.0, settleHours: 1.0);

        float half = archetype.DeadbandC / 2.0f;

        // One step of overshoot past the band edge is unavoidable for on/off equipment: the
        // thermostat can only switch at a step boundary. Bound it by what the equipment can
        // actually add in one step, rather than by a number picked to make the test pass.
        float maxOvershoot = OneStepSwingC(archetype, stepSeconds: 1.0);
        maxOvershoot.ShouldBeLessThan(
            0.05f, "one step should move the home far less than the deadband");

        run.MinIndoorC.ShouldBeGreaterThan(
            HeatingC - half - maxOvershoot,
            $"{archetypeName} fell below its heating band");
        run.MaxIndoorC.ShouldBeLessThan(
            CoolingC + half + maxOvershoot,
            $"{archetypeName} rose above its cooling band");

        // Guard against a vacuous pass: the home must actually be working, and must actually be
        // moving within the band rather than sitting frozen at one value. 1.2 shipped two tests
        // that held over a state that never changed, and this is that lesson applied.
        run.HeatingSteps.ShouldBeGreaterThan(0, "the home should have called for heat at 0 C");
        run.ElectricalKwh.ShouldBeGreaterThan(0.0);
        (run.MaxIndoorC - run.MinIndoorC).ShouldBeGreaterThan(
            0.1f, "the home should be cycling across its band, not pinned at one temperature");
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.3 unit: "backup heat engages below the cutoff and during recovery, and not
    /// otherwise."
    /// <para>
    /// All three clauses are asserted, including the negative one, because "engages when needed" is
    /// half a specification - backup that engaged always would satisfy it while being the single
    /// most expensive possible bug in this model.
    /// </para>
    /// </summary>
    [Fact]
    public void Backup_heat_engages_below_the_cutoff_and_during_recovery_and_not_otherwise()
    {
        HomeArchetype archetype = HomeArchetype.StandardHeatPump;
        HvacEquipment equipment = archetype.Equipment;

        equipment.BackupCutoffC.ShouldBe(-12.0f, "test reasoning below assumes this cutoff");

        // --- 1. Below the cutoff: the compressor is locked out entirely. ---
        float belowCutoff = equipment.BackupCutoffC - 1.0f;
        equipment.CompressorCapacityKw(belowCutoff)
            .ShouldBe(0.0f, "the compressor must be locked out below the cutoff");
        equipment.NeedsBackup(belowCutoff, requiredThermalKw: 5.0).ShouldBeTrue();

        HvacOutput cold = equipment.Run(HvacMode.Heating, belowCutoff, requiredThermalKw: 5.0);
        cold.BackupActive.ShouldBeTrue("below the cutoff all heat must come from backup");
        cold.ThermalKw.ShouldBeGreaterThan(0.0f);

        // Backup is resistance, so its electrical draw is its heat output plus the blower. That is
        // the whole reason this matters to the grid.
        Tolerance.ShouldBeClose(
            cold.ThermalKw + equipment.BlowerKw,
            cold.ElectricalKw,
            "backup electrical draw should equal its heat output plus blower",
            relative: 1e-5);

        // --- 2. Setback recovery: demand exceeds the derated compressor. ---
        float mildButCold = -5.0f;
        float compressorAt = equipment.CompressorCapacityKw(mildButCold);
        compressorAt.ShouldBeGreaterThan(0.0f, "the compressor should still run at -5 C");

        double deficitDemand = compressorAt + 2.0f;
        equipment.NeedsBackup(mildButCold, deficitDemand).ShouldBeTrue(
            "a demand above derated capacity cannot be met by the compressor alone");

        HvacOutput overCapacity = equipment.Run(HvacMode.Heating, mildButCold, deficitDemand);
        overCapacity.BackupActive.ShouldBeTrue();

        // --- 2b. Setback recovery PROPER: droop, with a demand the compressor could meet. ---
        //
        // This case was missing, and a probe found it: disabling the droop condition entirely left
        // this test passing, because 2a above exercises the CAPACITY path and I had labelled it
        // "recovery". Only the golden test noticed. Recovery is a home sitting below setpoint, not
        // a home whose steady-state load is too high, and they are different conditions reached by
        // different code - so the one PLAN.md actually names needs its own assertion.
        double easilyMet = compressorAt - 2.0f;
        easilyMet.ShouldBeGreaterThan(0.0, "the test needs a demand the compressor can meet");

        float bigDroop = equipment.SecondStageDroopC + 1.0f;
        equipment.NeedsBackup(mildButCold, easilyMet, bigDroop).ShouldBeTrue(
            "a home drooping below setpoint must bring in the second stage even when the " +
            "compressor could hold the load in steady state");

        HvacOutput recovering = equipment.Run(
            HvacMode.Heating, mildButCold, easilyMet, bigDroop);
        recovering.BackupActive.ShouldBeTrue();

        // On droop the element energises fully, which is what makes a city's backup heat one
        // synchronised step in load rather than a gentle ramp.
        recovering.ThermalKw.ShouldBeGreaterThan(
            equipment.BackupCapacityKw, "full element plus whatever the compressor contributes");

        // And just below the droop threshold it must NOT engage, or the threshold is decoration.
        float smallDroop = equipment.SecondStageDroopC - 0.1f;
        equipment.NeedsBackup(mildButCold, easilyMet, smallDroop).ShouldBeFalse(
            "droop below the threshold must not bring in resistance heat");

        // --- 3. Not otherwise: a demand the compressor can meet, in weather above the cutoff. ---
        double easyDemand = compressorAt - 2.0f;
        easyDemand.ShouldBeGreaterThan(0.0, "the test needs a demand the compressor can meet");
        equipment.NeedsBackup(mildButCold, easyDemand).ShouldBeFalse();
        equipment.Run(HvacMode.Heating, mildButCold, easyDemand)
            .BackupActive.ShouldBeFalse("backup must not run when the compressor can keep up");

        // And not when there is no demand at all, nor when cooling.
        equipment.NeedsBackup(belowCutoff, requiredThermalKw: 0.0).ShouldBeFalse();
        equipment.Run(HvacMode.Cooling, 35.0f, requiredThermalKw: -4.0)
            .BackupActive.ShouldBeFalse("cooling must never engage resistance heat");

        // --- 4. Equipment without a heat pump never reports backup. ---
        HomeArchetype.OlderGasFurnace.Equipment
            .NeedsBackup(-30.0f, requiredThermalKw: 20.0)
            .ShouldBeFalse("a gas furnace has no resistance backup to engage");
    }

    /// <summary>
    /// The cold-climate unit exists to show a flatter derate, so assert it actually does - the two
    /// heat-pump archetypes would otherwise be free to drift into being the same thing.
    /// </summary>
    [Fact]
    public void The_cold_climate_unit_derates_less_and_needs_backup_later()
    {
        HvacEquipment standard = HomeArchetype.StandardHeatPump.Equipment;
        HvacEquipment cold = HomeArchetype.ColdClimateHeatPump.Equipment;

        const float Outdoor = -10.0f;

        float standardFraction = HeatPumpPerformance.CapacityFraction(
            Outdoor, standard.CapacityFractionAtLowRating);
        float coldFraction = HeatPumpPerformance.CapacityFraction(
            Outdoor, cold.CapacityFractionAtLowRating);

        coldFraction.ShouldBeGreaterThan(standardFraction);

        // The standard unit is locked out at -15 C; the cold-climate one is not.
        standard.CompressorCapacityKw(-15.0f).ShouldBe(0.0f);
        cold.CompressorCapacityKw(-15.0f).ShouldBeGreaterThan(0.0f);
    }

    private static float OneStepSwingC(HomeArchetype archetype, double stepSeconds)
    {
        // The most heat the equipment can put in, over one step, divided by thermal mass.
        float capacity = Math.Max(
            archetype.Equipment.HeatingCapacityKw + archetype.Equipment.BackupCapacityKw,
            archetype.Equipment.CoolingCapacityKw);

        return (float)(capacity * (stepSeconds / 3600.0) / archetype.CapacityKwhPerC);
    }

    private static HomeArchetype ByName(string name)
    {
        foreach (HomeArchetype archetype in HomeArchetype.All)
        {
            if (string.Equals(archetype.Name, name, StringComparison.Ordinal))
            {
                return archetype;
            }
        }

        throw new ArgumentException($"No archetype named '{name}'.", nameof(name));
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.3's two HVAC metamorphic tests: statements about how the answer must <i>move</i>
/// when an input moves, which need no reference value at all. That is what makes them the strongest
/// guard here - the absolute energy figures depend on parameters nobody has calibrated yet, but
/// their direction does not.
/// </summary>
[Trait("Category", "Metamorphic")]
public sealed class HvacMetamorphicTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.3 metamorphic: "colder outdoor temperature never reduces heating energy."
    /// </summary>
    [Theory]
    [InlineData("older-gas")]
    [InlineData("electric-resistance")]
    [InlineData("standard-heat-pump")]
    [InlineData("cold-climate-heat-pump")]
    public void Colder_weather_never_reduces_heating_energy(string archetypeName)
    {
        HomeArchetype archetype = Flat(archetypeName, heatingC: 20.0f, coolingC: 26.0f);

        double previous = -1.0;
        foreach (float outdoorC in new[] { 15.0f, 10.0f, 5.0f, 0.0f, -5.0f, -10.0f, -18.0f })
        {
            HomeRun.Result run = HomeRun.Run(
                archetype, outdoorC, startIndoorC: 20.0f, hours: 8.0, settleHours: 1.0);

            if (previous >= 0.0)
            {
                run.ElectricalKwh.ShouldBeGreaterThanOrEqualTo(
                    previous - Slack(previous),
                    $"{archetypeName} used less energy at {outdoorC} C than at the warmer step");
            }

            previous = run.ElectricalKwh;
        }

        // The sweep must actually have cost something, or a model that always returned zero would
        // satisfy every inequality above.
        previous.ShouldBeGreaterThan(1.0, "the coldest case should use real energy");
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.3 metamorphic: "hotter never reduces cooling energy."
    /// </summary>
    [Theory]
    [InlineData("older-gas")]
    [InlineData("standard-heat-pump")]
    public void Hotter_weather_never_reduces_cooling_energy(string archetypeName)
    {
        HomeArchetype archetype = Flat(archetypeName, heatingC: 15.0f, coolingC: 24.0f);

        double previous = -1.0;
        foreach (float outdoorC in new[] { 26.0f, 30.0f, 34.0f, 38.0f, 42.0f })
        {
            HomeRun.Result run = HomeRun.Run(
                archetype, outdoorC, startIndoorC: 24.0f, hours: 8.0, settleHours: 1.0);

            if (previous >= 0.0)
            {
                run.ElectricalKwh.ShouldBeGreaterThanOrEqualTo(
                    previous - Slack(previous),
                    $"{archetypeName} used less cooling energy at {outdoorC} C than when cooler");
            }

            previous = run.ElectricalKwh;
        }

        previous.ShouldBeGreaterThan(1.0, "the hottest case should use real energy");
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.3 metamorphic: "better insulation (higher R) never increases HVAC energy for
    /// the same weather and setpoints."
    /// </summary>
    [Theory]
    [InlineData("electric-resistance")]
    [InlineData("standard-heat-pump")]
    public void Better_insulation_never_increases_energy(string archetypeName)
    {
        HomeArchetype baseArchetype = Flat(archetypeName, heatingC: 20.0f, coolingC: 26.0f);

        double previous = double.MaxValue;
        foreach (float resistance in new[] { 2.0f, 3.0f, 5.0f, 8.0f, 12.0f })
        {
            // Only R varies. Holding C fixed is the point: R is the envelope and C is the mass, so
            // changing both would confound insulation with thermal storage.
            HomeArchetype archetype = baseArchetype with { ResistanceCPerKw = resistance };

            HomeRun.Result run = HomeRun.Run(
                archetype, outdoorC: -5.0f, startIndoorC: 20.0f, hours: 8.0, settleHours: 1.0);

            run.ElectricalKwh.ShouldBeLessThanOrEqualTo(
                previous + Slack(previous == double.MaxValue ? 0.0 : previous),
                $"{archetypeName} used MORE energy at R={resistance} than at the leakier step");

            previous = run.ElectricalKwh;
        }

        previous.ShouldBeGreaterThan(0.0, "the best-insulated case should still use some energy");
    }

    /// <summary>
    /// Heating must get <b>less efficient</b> as it gets colder, measured through the integrated
    /// model as delivered heat per unit of electricity.
    /// <para>
    /// This exists because probing found the two energy tests above are <b>blind to efficiency</b>.
    /// Inverting the COP derate - making a heat pump more efficient the colder it gets - left all
    /// nine of them passing. With on/off equipment, total energy is dominated by <i>runtime</i>,
    /// and runtime saturates near 100% in cold weather, so "colder never reduces heating energy"
    /// really asserts "colder means more runtime" and never looks at COP at all.
    /// </para>
    /// <para>
    /// Delivered-heat-per-kWh is the quantity the derate actually moves, so this is the assertion
    /// that bites. Heat pumps only: a gas furnace's ratio is heat over blower draw, which carries
    /// no efficiency information.
    /// </para>
    /// <para>
    /// <b>On/off equipment only, and the exclusion is physics rather than convenience.</b> The
    /// modulating archetype fails this on the <i>correct</i> model, and investigating why is worth
    /// recording: it tracks a light load, so its fixed 0.3 kW blower is amortised over a larger
    /// delivery as the weather cools, and measured system efficiency therefore <i>rises</i> from
    /// 2.23 to 2.34 between 7 °C and 3 °C even though COP falls from 3.89 to 3.55. That is real -
    /// a constant parasitic load genuinely dominates at light load - so the right response is to
    /// scope this test to the case where delivered output is capacity rather than demand, and to
    /// leave the COP derate itself to
    /// <c>ThermalEdgeCaseTests.Cop_falls_and_capacity_shrinks_monotonically_as_it_gets_colder</c>,
    /// which tests it directly and with no blower in the way.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("standard-heat-pump")]
    public void Heating_gets_less_efficient_as_it_gets_colder(string archetypeName)
    {
        HomeArchetype archetype = Flat(archetypeName, heatingC: 20.0f, coolingC: 26.0f);

        double previousEfficiency = double.MaxValue;

        // All above the backup cutoff, so this measures the compressor's COP rather than the
        // step change when resistance backup takes over.
        foreach (float outdoorC in new[] { 7.0f, 3.0f, -1.0f, -5.0f, -9.0f })
        {
            HomeRun.Result run = HomeRun.Run(
                archetype, outdoorC, startIndoorC: 20.0f, hours: 8.0, settleHours: 1.0);

            run.ElectricalKwh.ShouldBeGreaterThan(0.0, "the home must have run");
            run.ThermalKwhMagnitude.ShouldBeGreaterThan(0.0);

            double efficiency = run.ThermalKwhMagnitude / run.ElectricalKwh;

            efficiency.ShouldBeLessThan(
                previousEfficiency,
                $"{archetypeName} delivered MORE heat per kWh at {outdoorC} C than when warmer");

            previousEfficiency = efficiency;
        }

        // A heat pump above its cutoff should still beat resistance heat, or the figures are wrong
        // in a way the monotonicity check alone would not reveal.
        previousEfficiency.ShouldBeGreaterThan(1.0);
    }

    /// <summary>
    /// On/off equipment switches at step boundaries, so a cycle can land one step either side
    /// between two runs. That makes energy monotone only up to one step of equipment output, which
    /// this bounds generously rather than hiding in a magic number.
    /// </summary>
    private static double Slack(double magnitude) => Math.Max(0.01, 0.005 * magnitude);

    private static HomeArchetype Flat(string archetypeName, float heatingC, float coolingC)
    {
        foreach (HomeArchetype archetype in HomeArchetype.All)
        {
            if (string.Equals(archetype.Name, archetypeName, StringComparison.Ordinal))
            {
                return archetype with { Schedule = HomeRun.Flat(heatingC, coolingC) };
            }
        }

        throw new ArgumentException($"No archetype named '{archetypeName}'.", nameof(archetypeName));
    }
}
