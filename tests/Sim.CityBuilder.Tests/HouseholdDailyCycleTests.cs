using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Devices;
using Sim.Core.Engine;
using Sim.Core.Thermal;
using Xunit;

namespace Sim.CityBuilder.Tests;

/// <summary>Lights, thermostats and hot water over a day (decision 0080).</summary>
[Trait("Category", "Analytical")]
public sealed class HouseholdDailyCycleTests
{
    private const int Hour = 3600;
    private const int Day = 24 * Hour;

    // CI repeats these day-long runs under coverage, where every simulated second costs far more
    // and threads contend for the hit counters. So they use fewer homes, on one thread.
    private static readonly CityParameters DayLongCity = CityParameters.Small with { HomeCount = 200 };

    [Fact]
    public void Lights_spike_in_the_morning_fall_by_midday_peak_at_nine_and_reach_night_level_by_one()
    {
        static float At(double hour) => Lighting.PowerKw((int)(hour * Hour), 0, occupied: true);

        At(7).ShouldBeGreaterThan(5 * At(4));
        At(7).ShouldBeGreaterThan(3 * At(12));
        At(17).ShouldBeGreaterThan(At(14));
        At(19).ShouldBeGreaterThan(At(17));
        At(21).ShouldBe(Lighting.PeakKw, 1e-6f);
        At(23).ShouldBeLessThan(At(22));
        At(1).ShouldBe(At(3), 1e-6f);
        Enumerable.Range(0, 24 * 60).Max(minute => At(minute / 60.0)).ShouldBe(At(21));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2700)]
    [InlineData(2700)]
    public void Lights_use_the_surveyed_daily_energy_whatever_the_shift(int shift)
    {
        double kwh = 0;
        for (int second = 0; second < Day; second++)
        {
            kwh += Lighting.PowerKw(second, shift, occupied: true) / 3600.0;
        }

        kwh.ShouldBe(Lighting.DailyKwh, 0.001);
    }

    [Fact]
    public void Lights_in_an_empty_home_stay_at_night_level() =>
        Lighting.PowerKw(21 * Hour, 0, occupied: false).ShouldBe(Lighting.PowerKw(3 * Hour, 0, occupied: true), 1e-6f);

    [Theory]
    [InlineData(-30, 38)]
    [InlineData(-15, 38)]
    [InlineData(10, 55)]
    [InlineData(35, 77)]
    [InlineData(45, 77)]
    public void Municipal_water_follows_outdoor_temperature(float outdoorC, double expectedF) =>
        ((MunicipalWater.TemperatureC(outdoorC) * 9.0 / 5.0) + 32).ShouldBe(expectedF, 0.01);

    [Fact]
    public void Colder_weather_never_lowers_hot_water_heat()
    {
        double previous = double.PositiveInfinity;
        for (float outdoor = -30; outdoor <= 45; outdoor += 0.5f)
        {
            double factor = MunicipalWater.DrawFactor(outdoor, 49);
            factor.ShouldBeLessThanOrEqualTo(previous);
            factor.ShouldBeGreaterThan(0);
            previous = factor;
        }

        MunicipalWater.DrawFactor(10, 49).ShouldBe(1.0, 1e-6);
    }

    [Fact]
    public void Each_generated_home_prefers_a_cooler_night_inside_the_comfort_bounds()
    {
        City city = CityGenerator.Generate(CityParameters.Small);

        city.Thermostats.Length.ShouldBeGreaterThan(1);
        foreach (HourlyThermostat profile in city.Thermostats)
        {
            float dayHeat = profile.Weekday[2 * 12];
            float nightHeat = profile.Weekday[2 * 3];
            nightHeat.ShouldBeLessThan(dayHeat);
            foreach (float setpoint in profile.Weekday)
            {
                ToF(setpoint).ShouldBeInRange(60, 80);
            }
        }

        city.Thermostats.ToArray().Select(profile => profile.Weekday[2 * 12]).Distinct().Count().ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(-20)]
    [InlineData(38)]
    public void Homes_stay_between_60_and_80_fahrenheit_through_an_extreme_day(float outdoorC)
    {
        City city = CityGenerator.Generate(DayLongCity);
        SimState state = new(city) { OutdoorC = outdoorC };
        EventDrivenEngine engine = new(state, maxDegreeOfParallelism: 1, seed: 5);
        float lowest = float.MaxValue;
        float highest = float.MinValue;
        for (int time = 300; time <= Day; time += 300)
        {
            engine.AdvanceTo(time);
            foreach (float indoor in state.HomeIndoorC)
            {
                lowest = Math.Min(lowest, indoor);
                highest = Math.Max(highest, indoor);
            }
        }

        ToF(lowest).ShouldBeGreaterThanOrEqualTo(60);
        ToF(highest).ShouldBeLessThanOrEqualTo(80);
    }

    [Theory]
    [InlineData(15, false)]
    [InlineData(5, true)]
    public void Homes_heat_for_comfort_only_when_it_is_cold_outside(float outdoorC, bool heats)
    {
        City city = CityGenerator.Generate(DayLongCity);
        SimState state = new(city) { OutdoorC = outdoorC };
        SimState referenceState = new(city) { OutdoorC = outdoorC };
        EventDrivenEngine engine = new(state, maxDegreeOfParallelism: 1, seed: 5, utcOffsetSeconds: 5 * Hour, relaxHeatingInWarmWeather: true);
        ReferenceEngine reference = new(referenceState, maxDegreeOfParallelism: 1, seed: 5, utcOffsetSeconds: 5 * Hour, relaxHeatingInWarmWeather: true);
        bool heated = false;
        for (int time = 60; time <= 5 * Hour; time += 60)
        {
            engine.AdvanceTo(time);
            reference.Run(60);
            heated |= state.HomeHvacMode.Contains(HvacMode.Heating);
        }

        heated.ShouldBe(heats);
        ToF(state.HomeIndoorC.ToArray().Min()).ShouldBeGreaterThanOrEqualTo(60);
        state.HomeIndoorC.SequenceEqual(referenceState.HomeIndoorC).ShouldBeTrue();
    }

    [Fact]
    public void Water_heaters_work_hardest_in_the_morning_and_evening_and_more_in_the_cold()
    {
        double[] cold = HourlyKwh(DeviceKind.WaterHeater, -5);
        double[] warm = HourlyKwh(DeviceKind.WaterHeater, 30);

        double morning = cold[6] + cold[7] + cold[8];
        double evening = cold[20] + cold[21] + cold[22];
        morning.ShouldBeGreaterThan(2 * (cold[12] + cold[13] + cold[14]));
        evening.ShouldBeGreaterThan(2 * (cold[2] + cold[3] + cold[4]));
        cold.Sum().ShouldBeGreaterThan(1.2 * warm.Sum());
    }

    [Fact]
    public void City_lighting_peaks_in_the_evening_and_both_engines_agree()
    {
        double[] events = HourlyKwh(DeviceKind.Lighting, 10);
        double[] reference = HourlyKwh(DeviceKind.Lighting, 10, useReference: true);

        events.ShouldBe(reference);
        Array.IndexOf(events, events.Max()).ShouldBeInRange(20, 21);
        events[7].ShouldBeGreaterThan(events[12]);
    }

    private static double[] HourlyKwh(DeviceKind kind, float outdoorC, bool useReference = false)
    {
        City city = CityGenerator.Generate(DayLongCity);
        int table = Enumerable.Range(0, city.Devices.Count).Single(index => city.Devices[index].Kind == kind);
        SimState state = new(city) { OutdoorC = outdoorC };
        EventDrivenEngine events = new(useReference ? new SimState(city) : state, maxDegreeOfParallelism: 1, seed: 5, utcOffsetSeconds: 0);
        ReferenceEngine reference = new(state, maxDegreeOfParallelism: 1, seed: 5, utcOffsetSeconds: 0);
        double[] kwh = new double[24];
        for (int second = 0; second < Day; second++)
        {
            if (useReference)
            {
                reference.Step();
            }
            else
            {
                events.AdvanceTo(second + 1);
            }

            foreach (float power in state.Devices[table].PowerKw)
            {
                kwh[second / Hour] += power / 3600.0;
            }
        }

        return kwh;
    }

    private static double ToF(float celsius) => (celsius * 9.0 / 5.0) + 32;
}
