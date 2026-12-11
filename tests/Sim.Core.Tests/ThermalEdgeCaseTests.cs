using Shouldly;
using Sim.Core.Thermal;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// The rejection and clamp paths of the thermal model.
/// <para>
/// These exist for the reason 1.2's <c>RegionPartition.Validate</c> taught: <b>a validator whose
/// rejections are untested is not known to reject anything.</b> Nothing in the happy path exercises
/// a malformed schedule or an extrapolated COP, so without this file those guards would be
/// decoration - and the schedule validator in particular is what stops a heating and cooling band
/// overlapping, which would show up as a home heating and cooling alternately forever rather than
/// as an error.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class ThermalEdgeCaseTests
{
    // ---------------------------------------------------------------------------------------
    // ThermalModel argument validation
    // ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0.0f, 3.0f, 1.0)]        // zero resistance: division by zero in the time constant
    [InlineData(-1.0f, 3.0f, 1.0)]
    [InlineData(5.0f, 0.0f, 1.0)]        // zero capacitance: same
    [InlineData(5.0f, -1.0f, 1.0)]
    [InlineData(5.0f, 3.0f, 0.0)]        // zero step
    [InlineData(5.0f, 3.0f, -60.0)]
    public void The_model_rejects_non_positive_parameters(
        float resistance, float capacity, double stepSeconds)
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => ThermalModel.Step(20.0f, 0.0f, 1.0f, resistance, capacity, stepSeconds));
    }

    [Fact]
    public void Holding_heat_rejects_a_non_positive_resistance()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => ThermalModel.HoldingHeatKw(20.0, 0.0, 0.0));

        // And is signed the right way round, which is easy to invert and impossible to notice
        // later: holding a warm home in cold weather needs heat ADDED.
        ThermalModel.HoldingHeatKw(20.0, 0.0, 5.0).ShouldBeGreaterThan(0.0);
        ThermalModel.HoldingHeatKw(20.0, 30.0, 5.0).ShouldBeLessThan(0.0);
    }

    // ---------------------------------------------------------------------------------------
    // HeatPumpPerformance clamps
    // ---------------------------------------------------------------------------------------

    [Fact]
    public void Cop_is_clamped_at_both_ends_of_extrapolation()
    {
        // Far below the low rating point the linear fit would run below 1 and eventually negative,
        // which is physically meaningless.
        HeatPumpPerformance.Cop(-60.0f, 3.4f, 2.1f)
            .ShouldBe(HeatPumpPerformance.MinimumCop);

        // Far above the high point it would exceed anything real.
        HeatPumpPerformance.Cop(60.0f, 3.4f, 2.1f)
            .ShouldBe(HeatPumpPerformance.MaximumCop);

        // And in between it interpolates, hitting the rating points exactly.
        HeatPumpPerformance.Cop(HeatPumpPerformance.HighRatingC, 3.4f, 2.1f)
            .ShouldBe(3.4f, 1e-4f);
        HeatPumpPerformance.Cop(HeatPumpPerformance.LowRatingC, 3.4f, 2.1f)
            .ShouldBe(2.1f, 1e-4f);
    }

    [Fact]
    public void Capacity_fraction_is_clamped_and_hits_its_rating_points()
    {
        HeatPumpPerformance.CapacityFraction(HeatPumpPerformance.HighRatingC, 0.62f)
            .ShouldBe(1.0f, 1e-4f);
        HeatPumpPerformance.CapacityFraction(HeatPumpPerformance.LowRatingC, 0.62f)
            .ShouldBe(0.62f, 1e-4f);

        // Deep cold drives the extrapolation to zero: the compressor delivers nothing, which is one
        // of the conditions backup covers.
        HeatPumpPerformance.CapacityFraction(-60.0f, 0.62f).ShouldBe(0.0f);

        // And mild weather is capped rather than running away.
        HeatPumpPerformance.CapacityFraction(60.0f, 0.62f).ShouldBe(1.2f);
    }

    [Fact]
    public void Cop_falls_and_capacity_shrinks_monotonically_as_it_gets_colder()
    {
        // The headline claim of PLAN 1.3's heat-pump item, asserted directly rather than left to
        // the integrated metamorphic tests.
        float previousCop = float.MaxValue;
        float previousCapacity = float.MaxValue;

        foreach (float outdoorC in new[] { 8.0f, 4.0f, 0.0f, -4.0f, -8.0f })
        {
            float cop = HeatPumpPerformance.Cop(outdoorC, 3.4f, 2.1f);
            float capacity = HeatPumpPerformance.CapacityFraction(outdoorC, 0.62f);

            cop.ShouldBeLessThan(previousCop);
            capacity.ShouldBeLessThan(previousCapacity);

            previousCop = cop;
            previousCapacity = capacity;
        }
    }

    // ---------------------------------------------------------------------------------------
    // ThermostatSchedule validation
    // ---------------------------------------------------------------------------------------

    [Fact]
    public void An_empty_schedule_is_rejected()
    {
        ArgumentException error = Should.Throw<ArgumentException>(() => new ThermostatSchedule());
        error.Message.ShouldContain("at least one window");
    }

    [Fact]
    public void A_schedule_that_does_not_start_at_midnight_is_rejected()
    {
        ArgumentException error = Should.Throw<ArgumentException>(
            () => new ThermostatSchedule(new SetpointWindow(6 * 3600, 20.0f, 24.0f)));
        error.Message.ShouldContain("must start at second 0");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(ThermostatSchedule.SecondsPerDay)]
    [InlineData(ThermostatSchedule.SecondsPerDay + 1)]
    public void A_window_outside_the_day_is_rejected(int startSecond)
    {
        ArgumentException error = Should.Throw<ArgumentException>(
            () => new ThermostatSchedule(
                new SetpointWindow(0, 17.0f, 26.0f),
                new SetpointWindow(startSecond, 20.0f, 24.0f)));

        // A negative start also fails the ordering check, so accept either message rather than
        // asserting on which guard fired first.
        error.Message.ShouldSatisfyAllConditions(
            () => error.Message.ShouldContain("Window 1"));
    }

    [Fact]
    public void Unsorted_or_duplicated_windows_are_rejected()
    {
        ArgumentException error = Should.Throw<ArgumentException>(
            () => new ThermostatSchedule(
                new SetpointWindow(0, 17.0f, 26.0f),
                new SetpointWindow(8 * 3600, 20.0f, 24.0f),
                new SetpointWindow(6 * 3600, 20.0f, 24.0f)));
        error.Message.ShouldContain("must be sorted");

        ArgumentException duplicate = Should.Throw<ArgumentException>(
            () => new ThermostatSchedule(
                new SetpointWindow(0, 17.0f, 26.0f),
                new SetpointWindow(0, 20.0f, 24.0f)));
        duplicate.Message.ShouldContain("must be sorted");
    }

    [Fact]
    public void A_window_with_no_satisfied_band_is_rejected()
    {
        // Heating setpoint above cooling setpoint: both modes would be unsatisfied everywhere and
        // the home would fight itself. This is the guard that makes Thermostat.Next's "they can
        // never both be true" comment true.
        ArgumentException error = Should.Throw<ArgumentException>(
            () => new ThermostatSchedule(new SetpointWindow(0, 25.0f, 20.0f)));
        error.Message.ShouldContain("no satisfied band");

        Should.Throw<ArgumentException>(
            () => new ThermostatSchedule(new SetpointWindow(0, 20.0f, 20.0f)));
    }

    [Fact]
    public void A_null_window_array_is_rejected()
    {
        Should.Throw<ArgumentNullException>(() => new ThermostatSchedule(null!));
    }

    // ---------------------------------------------------------------------------------------
    // ThermostatSchedule lookup
    // ---------------------------------------------------------------------------------------

    [Fact]
    public void The_schedule_selects_the_window_in_force()
    {
        ThermostatSchedule schedule = ThermostatSchedule.Conventional;
        schedule.Windows.Length.ShouldBe(5);

        // UTC, so local == sim time, keeping the arithmetic obvious.
        schedule.At(0, 0).HeatingC.ShouldBe(17.2f);                   // 00:00 night
        schedule.At(7 * 3600, 0).HeatingC.ShouldBe(20.0f);            // 07:00 morning comfort
        schedule.At(12 * 3600, 0).HeatingC.ShouldBe(17.2f);           // 12:00 away
        schedule.At(19 * 3600, 0).HeatingC.ShouldBe(20.0f);           // 19:00 evening comfort
        schedule.At(23 * 3600, 0).HeatingC.ShouldBe(17.2f);           // 23:00 night

        // Boundaries belong to the window that starts there, not the one before.
        schedule.At(6 * 3600, 0).HeatingC.ShouldBe(20.0f);
        schedule.At((6 * 3600) - 1, 0).HeatingC.ShouldBe(17.2f);
    }

    [Fact]
    public void The_schedule_repeats_daily_and_handles_offsets_and_pre_epoch_times()
    {
        ThermostatSchedule schedule = ThermostatSchedule.Conventional;

        // Day 2 and day 400 must match day 1.
        schedule.At(7 * 3600, 0).ShouldBe(schedule.At((7 * 3600) + 86_400, 0));
        schedule.At(7 * 3600, 0).ShouldBe(schedule.At((7 * 3600) + (400 * 86_400), 0));

        // A negative offset must not produce a negative second of day, which would select the
        // wrong window - C#'s % keeps the dividend's sign, so this needs the double modulo.
        ThermostatSchedule.LocalSecondOfDay(0, -8 * 3600).ShouldBe(16 * 3600);

        // Pre-epoch sim time, same trap.
        ThermostatSchedule.LocalSecondOfDay(-3600, 0).ShouldBe(23 * 3600);
        ThermostatSchedule.LocalSecondOfDay(-86_400, 0).ShouldBe(0);

        // Every instant of the day resolves to some window, with no gap anywhere.
        for (int second = 0; second < ThermostatSchedule.SecondsPerDay; second += 137)
        {
            _ = schedule.At(second, 0);
        }
    }

    // ---------------------------------------------------------------------------------------
    // Thermostat transitions
    // ---------------------------------------------------------------------------------------

    [Fact]
    public void The_deadband_switches_on_and_off_at_different_temperatures()
    {
        SetpointWindow window = new(0, 20.0f, 24.0f);
        const float Deadband = 1.0f;     // so the band is 19.5-20.5 heating, 23.5-24.5 cooling

        // Off stays off inside the satisfied band.
        Thermostat.Next(HvacMode.Off, 22.0f, window, Deadband).ShouldBe(HvacMode.Off);
        Thermostat.Next(HvacMode.Off, 19.6f, window, Deadband).ShouldBe(HvacMode.Off);
        Thermostat.Next(HvacMode.Off, 24.4f, window, Deadband).ShouldBe(HvacMode.Off);

        // Off starts heating only at the bottom of the band, not at the setpoint.
        Thermostat.Next(HvacMode.Off, 19.5f, window, Deadband).ShouldBe(HvacMode.Heating);
        Thermostat.Next(HvacMode.Off, 19.4f, window, Deadband).ShouldBe(HvacMode.Heating);

        // Heating keeps going past the setpoint, up to the top of the band. This asymmetry IS the
        // hysteresis: at 20.2 C the answer depends on what the home was doing.
        Thermostat.Next(HvacMode.Heating, 20.2f, window, Deadband).ShouldBe(HvacMode.Heating);
        Thermostat.Next(HvacMode.Off, 20.2f, window, Deadband).ShouldBe(HvacMode.Off);
        Thermostat.Next(HvacMode.Heating, 20.5f, window, Deadband).ShouldBe(HvacMode.Off);

        // Cooling is the mirror image.
        Thermostat.Next(HvacMode.Off, 24.5f, window, Deadband).ShouldBe(HvacMode.Cooling);
        Thermostat.Next(HvacMode.Cooling, 23.8f, window, Deadband).ShouldBe(HvacMode.Cooling);
        Thermostat.Next(HvacMode.Cooling, 23.5f, window, Deadband).ShouldBe(HvacMode.Off);
    }

    [Fact]
    public void A_schedule_change_can_hand_heating_straight_over_to_cooling()
    {
        // The case the mode switch has to survive: a home was heating to 22 C, the schedule drops
        // to an away window, and the home is now above the new cooling setpoint.
        SetpointWindow away = new(0, 15.0f, 18.0f);

        Thermostat.Next(HvacMode.Heating, 22.0f, away, deadbandC: 1.0f)
            .ShouldBe(HvacMode.Cooling);
        Thermostat.Next(HvacMode.Cooling, 14.0f, new SetpointWindow(0, 20.0f, 24.0f), 1.0f)
            .ShouldBe(HvacMode.Heating);
    }

    [Fact]
    public void The_thermostat_rejects_a_non_positive_deadband_and_an_unknown_mode()
    {
        SetpointWindow window = new(0, 20.0f, 24.0f);

        Should.Throw<ArgumentOutOfRangeException>(
            () => Thermostat.Next(HvacMode.Off, 20.0f, window, deadbandC: 0.0f));
        Should.Throw<ArgumentOutOfRangeException>(
            () => Thermostat.Next(HvacMode.Off, 20.0f, window, deadbandC: -1.0f));

        // A mode outside the enum: reachable through a cast, and silently treating it as Off would
        // make a home stop conditioning for no visible reason.
        Should.Throw<ArgumentOutOfRangeException>(
            () => Thermostat.Next((HvacMode)99, 20.0f, window));
    }

    [Fact]
    public void A_deadband_wider_than_the_setpoint_gap_is_reported_as_unsafe()
    {
        ThermostatSchedule tight = new(new SetpointWindow(0, 20.0f, 21.0f));

        Thermostat.IsDeadbandSafe(tight, 0.5f).ShouldBeTrue();
        Thermostat.IsDeadbandSafe(tight, 1.0f).ShouldBeFalse("equal gap already overlaps");
        Thermostat.IsDeadbandSafe(tight, 2.0f).ShouldBeFalse();

        // The shipped schedule must be safe with the shipped deadband, or every archetype is
        // misconfigured and nothing else in this file matters.
        Thermostat.IsDeadbandSafe(
            ThermostatSchedule.Conventional, Thermostat.DefaultDeadbandC).ShouldBeTrue();

        Should.Throw<ArgumentNullException>(() => Thermostat.IsDeadbandSafe(null!, 1.0f));
    }

    // ---------------------------------------------------------------------------------------
    // HvacEquipment edge cases
    // ---------------------------------------------------------------------------------------

    [Fact]
    public void Equipment_with_no_heating_or_cooling_does_nothing()
    {
        HvacEquipment nothing = new(
            HeatingKind.None,
            HeatingCapacityKw: 0.0f,
            CoolingCapacityKw: 0.0f,
            CoolingCop: 0.0f,
            CopAtHighRating: 0.0f,
            CopAtLowRating: 0.0f,
            CapacityFractionAtLowRating: 0.0f,
            BackupCutoffC: 0.0f,
            BackupCapacityKw: 0.0f,
            BlowerKw: 0.0f);

        nothing.Run(HvacMode.Heating, -20.0f, 10.0).ShouldBe(HvacOutput.Idle);
        nothing.Run(HvacMode.Cooling, 40.0f, -10.0).ShouldBe(HvacOutput.Idle);
        nothing.Run(HvacMode.Off, 0.0f, 0.0).ShouldBe(HvacOutput.Idle);
        nothing.CompressorCapacityKw(0.0f).ShouldBe(0.0f);
    }

    [Fact]
    public void Equipment_called_for_heat_it_does_not_need_stays_idle()
    {
        // A thermostat can still be in its heating band while internal gains already cover the
        // loss, which makes the requirement zero or negative. Running the blower anyway would
        // report load that does not exist.
        HvacEquipment equipment = HomeArchetype.StandardHeatPump.Equipment;

        equipment.Run(HvacMode.Heating, 5.0f, requiredThermalKw: 0.0).ShouldBe(HvacOutput.Idle);
        equipment.Run(HvacMode.Heating, 5.0f, requiredThermalKw: -2.0).ShouldBe(HvacOutput.Idle);
        equipment.Run(HvacMode.Cooling, 30.0f, requiredThermalKw: 0.0).ShouldBe(HvacOutput.Idle);
        equipment.Run(HvacMode.Cooling, 30.0f, requiredThermalKw: 3.0).ShouldBe(HvacOutput.Idle);
    }

    [Fact]
    public void An_unknown_mode_is_rejected_by_the_equipment()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => HomeArchetype.StandardHeatPump.Equipment.Run((HvacMode)99, 0.0f, 5.0));
    }

    [Fact]
    public void On_off_equipment_runs_flat_out_while_modulating_equipment_tracks_the_load()
    {
        HvacEquipment onOff = HomeArchetype.ElectricResistance.Equipment;
        HvacEquipment modulating = HomeArchetype.ColdClimateHeatPump.Equipment;

        onOff.Modulating.ShouldBeFalse();
        modulating.Modulating.ShouldBeTrue();

        // A small demand: the on/off unit still delivers its full rating.
        HvacOutput onOffOutput = onOff.Run(HvacMode.Heating, 0.0f, requiredThermalKw: 1.0);
        onOffOutput.ThermalKw.ShouldBe(onOff.HeatingCapacityKw, 1e-4f);

        // The modulating unit delivers the demand, with no droop to bring in a second stage.
        HvacOutput modulatingOutput = modulating.Run(
            HvacMode.Heating, 0.0f, requiredThermalKw: 1.0, droopC: 0.0f);
        modulatingOutput.ThermalKw.ShouldBe(1.0f, 1e-4f);
        modulatingOutput.BackupActive.ShouldBeFalse();
    }

    [Fact]
    public void Cooling_capacity_and_efficiency_fall_as_it_gets_hotter()
    {
        HvacEquipment equipment = HomeArchetype.OlderGasFurnace.Equipment;

        // A demand large enough to be capacity-limited at every temperature, so the comparison is
        // about available capacity rather than about the demand.
        const double Demand = -50.0;

        double previousRemoved = double.MaxValue;
        double previousEfficiency = double.MaxValue;

        foreach (float outdoorC in new[] { 30.0f, 35.0f, 40.0f, 45.0f })
        {
            HvacOutput output = equipment.Run(HvacMode.Cooling, outdoorC, Demand);

            double removed = -output.ThermalKw;
            double efficiency = removed / (output.ElectricalKw - equipment.BlowerKw);

            removed.ShouldBeLessThan(previousRemoved);
            efficiency.ShouldBeLessThan(previousEfficiency);

            previousRemoved = removed;
            previousEfficiency = efficiency;
        }

        // Clamped at the extremes rather than extrapolating to nonsense.
        HvacOutput extreme = equipment.Run(HvacMode.Cooling, 80.0f, Demand);
        (-extreme.ThermalKw).ShouldBeGreaterThan(0.0f);
        extreme.ElectricalKw.ShouldBeGreaterThan(0.0f);
    }

    [Fact]
    public void Archetypes_report_sane_time_constants_and_distinct_names()
    {
        HashSet<string> names = [];

        foreach (HomeArchetype archetype in HomeArchetype.All)
        {
            names.Add(archetype.Name).ShouldBeTrue($"'{archetype.Name}' is duplicated");

            // Real homes sit between a few hours and a couple of days. Outside that the thermostat
            // tests would be measuring something that is not a house.
            archetype.TimeConstantHours.ShouldBeInRange(
                4.0f, 48.0f, $"{archetype.Name} has an implausible time constant");

            Thermostat.IsDeadbandSafe(archetype.Schedule, archetype.DeadbandC)
                .ShouldBeTrue($"{archetype.Name}'s deadband overlaps its setpoints");
        }

        HomeArchetype.All.Length.ShouldBe(4);
    }

    [Fact]
    public void The_home_step_rejects_a_null_archetype()
    {
        Should.Throw<ArgumentNullException>(
            () => HomeThermalStep.Step(null!, 20.0f, HvacMode.Off, 0.0f, 0.0f, 0, 0, 1.0));
    }

    [Fact]
    public void A_home_with_no_equipment_drifts_towards_outdoors()
    {
        // The degenerate archetype: proves the step still integrates physics when the equipment
        // contributes nothing, which is also the path a gas-heated home takes in a power cut.
        HomeArchetype bare = HomeArchetype.OlderGasFurnace with
        {
            Equipment = HomeArchetype.OlderGasFurnace.Equipment with
            {
                HeatingKind = HeatingKind.None,
                CoolingCapacityKw = 0.0f,
            },
        };

        float indoorC = 20.0f;
        for (int i = 0; i < 3600; i++)
        {
            HomeThermalResult result = HomeThermalStep.Step(
                bare, indoorC, HvacMode.Off, outdoorC: -10.0f, internalGainKw: 0.0f,
                simTimeSeconds: i, utcOffsetSeconds: 0, stepSeconds: 1.0);

            indoorC = result.IndoorC;
            result.Hvac.ThermalKw.ShouldBe(0.0f);
        }

        indoorC.ShouldBeLessThan(20.0f, "with no heat the home must cool");
        indoorC.ShouldBeGreaterThan(-10.0f, "but never past outdoor temperature");
    }
}
