using Shouldly;
using Sim.Core.Devices;
using Sim.Core.Occupants;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>When a household's vehicle charges: from its return until its next departure.</summary>
[Trait("Category", "Unit")]
public sealed class VehicleChargingTests
{
    private const ulong Seed = 42;
    private const uint HomeId = 1;
    private const int StepSeconds = 60;
    private const long Day = 10L * Occupancy.SecondsPerDay;
    private const long Departure = Day + (8 * 3600);
    private const long Arrival = Day + (17 * 3600) + 1800;

    private static readonly EvChargerSpec Charger = new(MaxPowerKw: 6f, ChargeEfficiency: 0.9f);

    // No spread, so the vehicle leaves at 08:00 and returns at 17:30 every day.
    private static readonly OccupancyProfile Commuter = OccupancyProfile.NineToFive with
    {
        DepartureSpreadSeconds = 0,
        ReturnSpreadSeconds = 0,
        VacationDaysPerYear = 0,
        DailyDrivingKwh = 9.0,
    };

    [Theory]
    [InlineData(0, 6f)]
    [InlineData(-20, 4f)] // Plugged in for 40 of the 60 seconds.
    public void An_arrival_brings_a_days_driving_and_charges_for_the_time_plugged_in(int offset, float expectedKw)
    {
        VehicleChargingStep step = Charge(Arrival + offset, remainingNeedKwh: 0);

        step.PowerKw.ShouldBe(expectedKw, 1e-5f);
        step.ResetNeedKwh.ShouldBe(9.0);
    }

    [Fact]
    public void A_step_that_ends_as_the_vehicle_arrives_does_not_start_the_session()
    {
        Charge(Arrival - StepSeconds, remainingNeedKwh: 5).ShouldBe(default);
    }

    [Fact]
    public void Charging_continues_after_midnight_without_a_new_session()
    {
        VehicleChargingStep step = Charge(Day, remainingNeedKwh: 5);

        step.PowerKw.ShouldBe(6f);
        step.ResetNeedKwh.ShouldBeNull();
        Charge(Day, remainingNeedKwh: 0).ShouldBe(default);
    }

    [Fact]
    public void Charging_stops_at_departure()
    {
        // Plugged in for 15 of the 60 seconds.
        Charge(Departure - 15, remainingNeedKwh: 5).PowerKw.ShouldBe(1.5f, 1e-5f);
        Charge(Departure, remainingNeedKwh: 5).ShouldBe(default);
    }

    [Fact]
    public void The_last_step_draws_only_what_the_vehicle_still_needs()
    {
        // 0.045 kWh at the battery is 0.05 kWh at the meter, which is 3 kW for a minute.
        Charge(Arrival + 3600, remainingNeedKwh: 0.045).PowerKw.ShouldBe(3f, 1e-5f);
    }

    [Fact]
    public void Arrival_follows_local_time()
    {
        const int UtcOffsetSeconds = -8 * 3600;

        Charge(Arrival + (8 * 3600), remainingNeedKwh: 0, utcOffsetSeconds: UtcOffsetSeconds)
            .ShouldBe(new VehicleChargingStep(6f, 9.0));
    }

    [Fact]
    public void A_household_that_never_commutes_does_not_charge()
    {
        Charge(Arrival, remainingNeedKwh: 5, Commuter with { AwayDuringDay = false }).ShouldBe(default);
    }

    [Fact]
    public void The_vehicle_is_away_for_the_whole_vacation()
    {
        OccupancyProfile traveler = Commuter with { VacationDaysPerYear = 14 };
        bool Away(long day) => Occupancy.IsOnVacation(Seed, HomeId, traveler, day);
        int[] days = [.. Enumerable.Range(1, 2 * Occupancy.VacationCycleDays)];
        long lastDayHome = days.First(day => !Away(day) && Away(day + 1));
        long firstDayBack = days.First(day => Away(day - 1) && !Away(day));

        // It leaves at midnight, halfway through this step, rather than at 08:00.
        long midnight = (lastDayHome + 1) * Occupancy.SecondsPerDay;
        Charge(midnight - 30, remainingNeedKwh: 5, traveler).PowerKw.ShouldBe(3f, 1e-5f);
        Charge(midnight, remainingNeedKwh: 5, traveler).ShouldBe(default);

        // No vehicle came home the evening before the first day back, so nothing charges that morning.
        long back = firstDayBack * Occupancy.SecondsPerDay;
        Charge(back, remainingNeedKwh: 5, traveler).ShouldBe(default);
        Charge(back + (Arrival - Day), remainingNeedKwh: 5, traveler).ResetNeedKwh.ShouldBe(9.0);
    }

    private static VehicleChargingStep Charge(
        long simTime, double remainingNeedKwh, OccupancyProfile? profile = null, int utcOffsetSeconds = 0) =>
        VehicleCharging.Step(
            Charger, profile ?? Commuter, remainingNeedKwh, Seed, HomeId, simTime, utcOffsetSeconds, StepSeconds);
}
