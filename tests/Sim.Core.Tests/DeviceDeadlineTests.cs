using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Devices;
using Sim.Core.Engine;
using Sim.Core.Thermal;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

public sealed class DeviceDeadlineTests
{
    [Theory]
    [InlineData(20f, 32f, 20.015f)]
    [InlineData(23f, 8f, 22.985f)]
    [Trait("Category", "Analytical")]
    public void Thermal_forecast_reaches_a_limit_within_one_reference_second(float start, float outdoor, float limit)
    {
        const float Resistance = 3f;
        const float Capacity = 2.5f;
        bool rising = outdoor > start;
        float indoor = start;
        long ticks = 0;
        while (rising ? indoor < limit : indoor > limit)
        {
            indoor = ThermalModel.Step(indoor, outdoor, 0, Resistance, Capacity, 1);
            ticks++;
            ticks.ShouldBeLessThan(1000);
        }

        long forecast = DeviceDeadlines.ThermalSeconds(start, outdoor, limit, Resistance * Capacity * 3600);
        Math.Abs(forecast - ticks).ShouldBeLessThanOrEqualTo(1);
        DeviceDeadlines.ThermalSeconds(start, outdoor, outdoor, Resistance * Capacity * 3600).ShouldBe(long.MaxValue);
    }

    [Theory]
    [InlineData(0.005)]
    [InlineData(0.21)]
    [InlineData(7)]
    [Trait("Category", "Analytical")]
    public void Ev_deadline_matches_the_first_second_of_curtailed_charge(double initialNeed)
    {
        EvChargerSpec spec = EvChargerSpec.Level2;
        EvSession session = new(0, 10_000, initialNeed);
        long forecast = DeviceDeadlines.EvSecondsUntilPowerLimit(initialNeed,
            spec.MaxPowerKw * (1.0 / 3600.0) * spec.ChargeEfficiency);

        for (long tick = 0; tick < session.DepartureSecond; tick++)
        {
            EvChargeResult step = EvCharger.Step(spec, session, initialNeed, tick, 1);
            if (step.PowerKw < spec.MaxPowerKw)
            {
                Math.Abs(forecast - tick).ShouldBeLessThanOrEqualTo(1);
                return;
            }

            initialNeed = step.RemainingNeedKwh;
        }

        throw new InvalidOperationException("The test session must reach its charging limit.");
    }

    [Theory]
    [InlineData(0.20015f, -1)]
    [InlineData(0.9f, 1)]
    [InlineData(0.99985f, 1)]
    [Trait("Category", "Property")]
    public void Battery_deadline_never_passes_a_nameplate_power_change(float fraction, int direction)
    {
        BatterySpec spec = BatterySpec.Typical;
        long safeTicks = DeviceDeadlines.BatterySecondsUntilPowerLimit(spec, fraction);
        float request = direction > 0 ? spec.MaxChargeKw : -spec.MaxDischargeKw;
        safeTicks.ShouldBeGreaterThan(0);
        for (int tick = 0; tick < safeTicks; tick++)
        {
            BatteryResult step = Battery.Apply(spec, fraction * spec.CapacityKwh, request, 1);
            step.PowerKw.ShouldBe(request);
            fraction = (float)(step.StoredKwh / spec.CapacityKwh);
        }

        int remaining = 0;
        while (Battery.Apply(spec, fraction * spec.CapacityKwh, request, 1) is var hold && hold.PowerKw == request)
        {
            fraction = (float)(hold.StoredKwh / spec.CapacityKwh);
            remaining++;
            remaining.ShouldBeLessThan(1000);
        }
    }

    [Fact]
    [Trait("Category", "Equivalence")]
    public void A_broadcast_wakes_a_sleeping_battery_and_applies_frequency_with_the_requested_sign()
    {
        City city = new TestCityBuilder().WithTransformer(0, 2)
            .WithDevice(DeviceKind.Battery, [0]).WithDevice(DeviceKind.Battery, [1], enrolled: false).Build();
        GridBroadcasts grid = new(
            [new(10, -1f, 0), new(12, -1f, 0.01f), new(14, null, -0.005f), new(16, null, 0)], 100);
        SimState expected = MakeIdle(city);
        SimState actual = MakeIdle(city);
        ReferenceEngine reference = new(expected, broadcasts: grid, utcOffsetSeconds: 0, seed: 55);
        EventDrivenEngine events = new(actual, broadcasts: grid, utcOffsetSeconds: 0, seed: 55);

        float[] firstBattery = [0f, -1f, 0f, -0.5f, 0f];
        int[] checkpoints = [10, 11, 13, 15, 17];
        for (int checkpoint = 0; checkpoint < checkpoints.Length; checkpoint++)
        {
            int target = checkpoints[checkpoint];
            reference.Run(target - (int)expected.SimTimeSeconds);
            events.AdvanceTo(target);
            actual.HomeNetKw.ToArray().ShouldBe(expected.HomeNetKw.ToArray());
            actual.HomeNetKw[0].ShouldBe(firstBattery[checkpoint], 1e-6f);
            actual.HomeNetKw[1].ShouldBe(0f);
        }

        events.HomeUpdates.ShouldBeLessThan(2 * actual.SimTimeSeconds);
    }

    private static SimState MakeIdle(City city)
    {
        // Match starting equilibrium for each home's actual occupancy on the date.
        SimState state = new(city) { OutdoorC = 20 };
        for (int home = 0; home < city.HomeCount; home++)
        {
            float gain = Occupants.Occupancy.InternalGainKw(55, city.HomeIds[home],
                Occupants.OccupancyProfile.NineToFive, 0, 0);
            state.HomeIndoorCWritable[home] = (float)ThermalModel.SteadyStateC(20, gain, HomeArchetype.OlderGasFurnace.ResistanceCPerKw);
        }

        foreach (DeviceState row in state.Devices)
        {
            row.StateOfChargeFractionWritable.AsSpan().Fill(0.5f);
        }

        return state;
    }
}
