using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Sim.Core.Occupants;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

[Trait("Category", "Unit")]
public sealed class OccupantEngineTests
{
    private const ulong Seed = 42;

    [Fact]
    public void Occupied_homes_warm_the_house_and_draw_heat_from_the_water_tank()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 1)
            .WithDevice(DeviceKind.WaterHeater, [0])
            .Build();
        uint homeId = city.HomeIds[0];
        OccupancyProfile profile = OccupancyProfile.NineToFive;
        const long Morning = 7 * 3600;
        long[] mornings = Enumerable.Range(0, Occupancy.VacationCycleDays)
            .Select(day => (day * (long)Occupancy.SecondsPerDay) + Morning)
            .ToArray();
        long occupied = mornings.First(time => Occupancy.IsHome(Seed, homeId, profile, time, 0));
        long vacation = mornings.First(time => Occupancy.IsOnVacation(
            Seed, homeId, profile, Occupancy.LocalDay(time, 0)));

        SimState occupiedState = new(city) { SimTimeSeconds = occupied };
        SimState vacationState = new(city) { SimTimeSeconds = vacation };
        new ReferenceEngine(occupiedState, seed: Seed, utcOffsetSeconds: 0).Step(60);
        new ReferenceEngine(vacationState, seed: Seed, utcOffsetSeconds: 0).Step(60);

        occupiedState.HomeIndoorC[0].ShouldBeGreaterThan(vacationState.HomeIndoorC[0]);
        occupiedState.Devices[0].TemperatureC[0].ShouldBeLessThan(vacationState.Devices[0].TemperatureC[0]);
    }

    [Fact]
    public void An_unfinished_charge_continues_after_midnight_and_stops_at_departure()
    {
        (SimState state, ReferenceEngine engine, long arrival, long midnight, long departure) =
            CreateEvSession();
        DeviceState charger = state.Devices[0];

        state.SimTimeSeconds = arrival;
        engine.Step();
        double remainingAtArrival = charger.RemainingNeedKwh[0];
        remainingAtArrival.ShouldBeGreaterThan(0.0);

        // Jump the clock without delivering energy during the gap, as if charging was curtailed.
        state.SimTimeSeconds = midnight;
        engine.Step();
        charger.PowerKw[0].ShouldBeGreaterThan(0f);
        charger.RemainingNeedKwh[0].ShouldBeLessThan(remainingAtArrival);

        state.SimTimeSeconds = departure;
        engine.Step();
        charger.PowerKw[0].ShouldBe(0f);
    }

    [Fact]
    public void A_step_that_straddles_arrival_charges_for_the_plugged_in_fraction()
    {
        (SimState state, ReferenceEngine engine, long arrival, _, _) = CreateEvSession();
        state.SimTimeSeconds = arrival - 1;

        engine.Step(2);

        DeviceTable table = state.City.Devices[0];
        state.Devices[0].PowerKw[0].ShouldBe(table.MaxChargeKw[0] / 2f, 1e-5f);
    }

    [Fact]
    public void A_step_that_straddles_departure_charges_for_the_plugged_in_fraction()
    {
        (SimState state, ReferenceEngine engine, long arrival, _, long departure) = CreateEvSession();
        state.SimTimeSeconds = arrival;
        engine.Step();

        DeviceState charger = state.Devices[0];
        double remainingBefore = charger.RemainingNeedKwh[0];
        state.SimTimeSeconds = departure - 1;
        engine.Step(2);

        float rating = state.City.Devices[0].MaxChargeKw[0];
        charger.PowerKw[0].ShouldBe(rating / 2f, 1e-5f);
        (remainingBefore - charger.RemainingNeedKwh[0]).ShouldBe(rating * (double)0.90f / 3600.0, 1e-8);
    }

    [Fact]
    [Trait("Category", "Determinism")]
    public void Active_ev_sessions_match_bit_for_bit_across_thread_counts()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 1)
            .WithTransformer(circuit: 1, homeCount: 1)
            .WithDevice(DeviceKind.EvCharger, [0, 1])
            .Build();
        uint first = city.HomeIds[0];
        uint second = city.HomeIds[1];
        OccupancyProfile profile = OccupancyProfile.NineToFive;
        int day = Enumerable.Range(0, Occupancy.VacationCycleDays).First(candidate =>
            !Occupancy.IsOnVacation(Seed, first, profile, candidate) &&
            !Occupancy.IsOnVacation(Seed, second, profile, candidate));
        long dayStart = day * (long)Occupancy.SecondsPerDay;
        long[] arrivals =
        [
            dayStart + Occupancy.ReturnSecond(Seed, first, profile, day),
            dayStart + Occupancy.ReturnSecond(Seed, second, profile, day),
        ];

        SimState serial = new(city);
        SimState parallel = new(city);
        ReferenceEngine serialEngine = new(serial, maxDegreeOfParallelism: 1, seed: Seed, utcOffsetSeconds: 0);
        ReferenceEngine parallelEngine = new(parallel, maxDegreeOfParallelism: 2, seed: Seed, utcOffsetSeconds: 0);

        foreach (long arrival in arrivals.Distinct().Order())
        {
            serial.SimTimeSeconds = arrival;
            parallel.SimTimeSeconds = arrival;
            serialEngine.Step();
            parallelEngine.Step();

            for (int device = 0; device < city.DeviceCount; device++)
            {
                BitConverter.SingleToInt32Bits(parallel.Devices[0].PowerKw[device])
                    .ShouldBe(BitConverter.SingleToInt32Bits(serial.Devices[0].PowerKw[device]));
                BitConverter.DoubleToInt64Bits(parallel.Devices[0].RemainingNeedKwh[device])
                    .ShouldBe(BitConverter.DoubleToInt64Bits(serial.Devices[0].RemainingNeedKwh[device]));
            }

            BitConverter.DoubleToInt64Bits(parallel.SubstationNetKw[0])
                .ShouldBe(BitConverter.DoubleToInt64Bits(serial.SubstationNetKw[0]));
        }

        serial.Devices[0].PowerKw[0].ShouldBePositive();
        serial.Devices[0].PowerKw[1].ShouldBePositive();
    }

    private static (SimState State, ReferenceEngine Engine, long Arrival, long Midnight, long Departure)
        CreateEvSession()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 1)
            .WithDevice(DeviceKind.EvCharger, [0])
            .Build();
        SimState state = new(city);
        ReferenceEngine engine = new(state, maxDegreeOfParallelism: 1, seed: Seed, utcOffsetSeconds: 0);
        uint homeId = city.HomeIds[0];
        OccupancyProfile profile = OccupancyProfile.For(HouseholdSchedule.NineToFive);
        int day = Enumerable.Range(0, Occupancy.VacationCycleDays - 1).First(d =>
            !Occupancy.IsOnVacation(Seed, homeId, profile, d) &&
            !Occupancy.IsOnVacation(Seed, homeId, profile, d + 1));
        long midnight = (day + 1L) * Occupancy.SecondsPerDay;
        long arrival = midnight - Occupancy.SecondsPerDay + Occupancy.ReturnSecond(Seed, homeId, profile, day);
        long departure = midnight + Occupancy.DepartureSecond(Seed, homeId, profile, day + 1);
        return (state, engine, arrival, midnight, departure);
    }
}
