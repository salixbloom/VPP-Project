using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Core.Occupants;
using Sim.Core.Thermal;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

public sealed class EventDrivenEngineTests
{
    private const ulong Seed = 930;

    [Fact]
    [Trait("Category", "Unit")]
    public void Fixed_point_homes_sleep_until_the_weather_broadcast()
    {
        City city = new TestCityBuilder().WithTransformer(0, 2).WithDevice(DeviceKind.SolarPv, [0, 1]).Build();
        SimState state = AtEquilibrium(city);
        EventDrivenEngine engine = new(state, seed: Seed, utcOffsetSeconds: 0, weather: new SolarAt600());

        engine.AdvanceTo(600);
        engine.HomeUpdates.ShouldBe(2);
        state.SimTimeSeconds.ShouldBe(600);
        state.HomeNetKw.ToArray().ShouldBe([0f, 0f]);

        engine.AdvanceTo(601);
        engine.HomeUpdates.ShouldBe(4);
        state.HomeNetKw[0].ShouldBeLessThan(0f);
        state.TransformerNetKw[0].ShouldBe((double)state.HomeNetKw[0] + state.HomeNetKw[1]);

        engine.AdvanceTo(1200);
        engine.HomeUpdates.ShouldBe(4);
        Should.Throw<ArgumentOutOfRangeException>(() => engine.AdvanceTo(1199));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_manual_weather_change_reopens_sleeping_homes()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.SolarPv, [0]).Build();
        SimState state = AtEquilibrium(city);
        EventDrivenEngine engine = new(state, seed: Seed, utcOffsetSeconds: 0);

        engine.AdvanceTo(100);
        engine.HomeUpdates.ShouldBe(1);
        state.IrradianceWPerM2 = 500;
        engine.AdvanceTo(101);

        engine.HomeUpdates.ShouldBe(2);
        state.HomeNetKw[0].ShouldBeLessThan(0f);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Observers_get_every_completed_second_without_waking_idle_homes()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).Build();
        CountingObserver observer = new();
        EventDrivenEngine engine = new(AtEquilibrium(city), seed: Seed, utcOffsetSeconds: 0, gridObserver: observer);
        engine.AdvanceTo(17);
        observer.Steps.ShouldBe(17);
        engine.HomeUpdates.ShouldBe(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [Trait("Category", "Equivalence")]
    public void Mixed_households_match_the_reference_at_checkpoints(int threads)
    {
        City city = new TestCityBuilder()
            .WithTransformer(0, 2).WithTransformer(0, 2)
            .WithTransformer(1, 2).WithTransformer(1, 2)
            .WithDevice(DeviceKind.BaseLoad, [0, 4])
            .WithDevice(DeviceKind.HeatPump, [0, 2, 3, 4, 6, 7])
            .WithDevice(DeviceKind.Battery, [0, 5])
            .WithDevice(DeviceKind.EvCharger, [0, 6])
            .WithDevice(DeviceKind.WaterHeater, [4, 5])
            .WithDevice(DeviceKind.SolarPv, [0, 1, 2, 4, 6, 7]).Build();
        SimState expected = AtEquilibrium(city);
        SimState actual = AtEquilibrium(city);
        // A moving temperature forces second-granularity integration in households
        // that would otherwise be eligible to sleep.
        actual.HomeIndoorCWritable[3] = expected.HomeIndoorCWritable[3] = 16;
        SolarAt600 weather = new();
        ReferenceEngine reference = new(expected, seed: Seed, utcOffsetSeconds: 0, weather: weather,
            maxDegreeOfParallelism: 1);
        EventDrivenEngine engine = new(actual, RegionPartition.SplitCircuits(city, 2), threads,
            seed: Seed, utcOffsetSeconds: 0, weather: weather);
        foreach (int checkpoint in new[] { 1, 125, 300, 599, 600, 601, 800, 1200 })
        {
            reference.Run(checkpoint - (int)expected.SimTimeSeconds);
            engine.AdvanceTo(checkpoint);
            actual.SimTimeSeconds.ShouldBe(expected.SimTimeSeconds);
            actual.HomeIndoorC.ToArray().ShouldBe(expected.HomeIndoorC.ToArray());
            actual.HomeHvacMode.ToArray().ShouldBe(expected.HomeHvacMode.ToArray());
            if (checkpoint == 125)
            {
                actual.HomeNetKw.ToArray().ShouldContain(load => load > 0f);
            }
            actual.HomeNetKw.ToArray().ShouldBe(expected.HomeNetKw.ToArray());
            for (int transformer = 0; transformer < city.TransformerCount; transformer++)
            {
                RegionRange homes = city.TransformerRanges[transformer];
                double scratch = 0;
                foreach (float load in actual.HomeNetKw.Slice(homes.Start, homes.Count))
                {
                    scratch += load;
                }

                actual.TransformerNetKw[transformer].ShouldBe(scratch, 1e-9);
            }

            for (int circuit = 0; circuit < city.CircuitCount; circuit++)
            {
                actual.CircuitNetKw[circuit].ShouldBe(expected.CircuitNetKw[circuit], 1e-9);
            }

            actual.SubstationNetKw[0].ShouldBe(expected.SubstationNetKw[0], 1e-9);

            foreach (DeviceState device in actual.Devices)
            {
                DeviceState referenceDevice = expected.Devices.Single(x => x.Kind == device.Kind);
                device.PowerKw.ToArray().ShouldBe(referenceDevice.PowerKw.ToArray());
                device.StateOfChargeFraction.ToArray().ShouldBe(referenceDevice.StateOfChargeFraction.ToArray());
                device.TemperatureC.ToArray().ShouldBe(referenceDevice.TemperatureC.ToArray());
                device.Heating.ToArray().ShouldBe(referenceDevice.Heating.ToArray());
                device.RemainingNeedKwh.ToArray().ShouldBe(referenceDevice.RemainingNeedKwh.ToArray());
            }
        }

        engine.HomeUpdates.ShouldBeLessThan(1200L * city.HomeCount);
        actual.HomeNetKw.ToArray().ShouldContain(load => load < 0f);
    }

    [Fact]
    [Trait("Category", "Equivalence")]
    public void A_battery_at_its_charge_limit_sleeps_until_solar_changes()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1)
            .WithDevice(DeviceKind.SolarPv, [0]).WithDevice(DeviceKind.Battery, [0]).Build();
        SimState actual = AtEquilibrium(city);
        SimState expected = AtEquilibrium(city);
        actual.IrradianceWPerM2 = expected.IrradianceWPerM2 = 500;
        int battery = city.Devices[0].Kind == DeviceKind.Battery ? 0 : 1;
        actual.DevicesWritable[battery].StateOfChargeFractionWritable[0] = 0.99999f;
        expected.DevicesWritable[battery].StateOfChargeFractionWritable[0] = 0.99999f;

        EventDrivenEngine engine = new(actual, seed: Seed, utcOffsetSeconds: 0);
        new ReferenceEngine(expected, seed: Seed, utcOffsetSeconds: 0).Run(90);
        engine.AdvanceTo(90);

        engine.HomeUpdates.ShouldBeLessThan(10);
        actual.Devices[battery].PowerKw[0].ShouldBe(0f);
        actual.Devices[battery].StateOfChargeFraction[0].ShouldBe(expected.Devices[battery].StateOfChargeFraction[0]);
        actual.HomeNetKw[0].ShouldBe(expected.HomeNetKw[0]);
        actual.HomeNetKw[0].ShouldBeLessThan(0f);
    }

    [Fact]
    [Trait("Category", "Equivalence")]
    public void A_fixed_point_home_wakes_for_its_thermostat_transition()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.HeatPump, [0]).Build();
        const int WakeTime = 6 * 3600;
        const int Start = WakeTime - 30;
        float gain = Occupancy.InternalGainKw(Seed, city.HomeIds[0], OccupancyProfile.NineToFive, Start, 0);
        float outdoor = 18f - (gain * HomeArchetype.OlderGasFurnace.ResistanceCPerKw);
        SimState actual = new(city) { SimTimeSeconds = Start, OutdoorC = outdoor };
        SimState expected = new(city) { SimTimeSeconds = Start, OutdoorC = outdoor };
        actual.HomeIndoorCWritable[0] = expected.HomeIndoorCWritable[0] = 18f;
        EventDrivenEngine engine = new(actual, seed: Seed, utcOffsetSeconds: 0);
        ReferenceEngine reference = new(expected, seed: Seed, utcOffsetSeconds: 0);

        engine.AdvanceTo(WakeTime);
        engine.HomeUpdates.ShouldBe(1);
        actual.HomeNetKw[0].ShouldBe(0f);

        engine.AdvanceTo(WakeTime + 1);
        reference.Run(31);
        actual.HomeNetKw[0].ShouldBeGreaterThan(0f);
        Checkpoint(actual).ShouldBe(Checkpoint(expected));
    }

    [Fact]
    [Trait("Category", "Equivalence")]
    public void A_sleeping_ev_wakes_when_the_household_returns()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.EvCharger, [0]).Build();
        OccupancyProfile profile = OccupancyProfile.NineToFive;
        uint id = city.HomeIds[0];
        long day = Enumerable.Range(0, 365).First(value => !Occupancy.IsOnVacation(Seed, id, profile, value));
        long arrival = day * Occupancy.SecondsPerDay + Occupancy.ReturnSecond(Seed, id, profile, day);
        SimState actual = new(city) { OutdoorC = 20, SimTimeSeconds = arrival - 20 };
        SimState expected = new(city) { OutdoorC = 20, SimTimeSeconds = arrival - 20 };

        EventDrivenEngine engine = new(actual, seed: Seed, utcOffsetSeconds: 0);
        ReferenceEngine reference = new(expected, seed: Seed, utcOffsetSeconds: 0);
        reference.Run(20);
        engine.AdvanceTo(arrival);
        actual.Devices[0].PowerKw[0].ShouldBe(0f);
        engine.HomeUpdates.ShouldBeLessThan(20);

        engine.AdvanceTo(arrival + 1);
        reference.Step();
        actual.Devices[0].PowerKw[0].ShouldBeGreaterThan(0f);
        actual.Devices[0].PowerKw[0].ShouldBe(expected.Devices[0].PowerKw[0]);
        actual.Devices[0].RemainingNeedKwh[0].ShouldBe(expected.Devices[0].RemainingNeedKwh[0]);
        actual.HomeIndoorC[0].ShouldBe(expected.HomeIndoorC[0]);
    }

    [Fact]
    [Trait("Category", "Determinism")]
    public void The_event_calendar_is_bit_identical_at_one_and_four_threads()
    {
        City city = new TestCityBuilder()
            .WithTransformer(0, 2).WithTransformer(1, 2).WithTransformer(2, 2).WithTransformer(3, 2)
            .WithDevice(DeviceKind.BaseLoad, [0, 2, 4, 6])
            .WithDevice(DeviceKind.SolarPv, [1, 3, 5, 7]).Build();
        EventDrivenEngine serial = new(AtEquilibrium(city), maxDegreeOfParallelism: 1,
            seed: Seed, utcOffsetSeconds: 0, weather: new SolarAt600());
        EventDrivenEngine parallel = new(AtEquilibrium(city), maxDegreeOfParallelism: 4,
            seed: Seed, utcOffsetSeconds: 0, weather: new SolarAt600());

        foreach (int time in new[] { 1, 300, 601, 900 })
        {
            serial.AdvanceTo(time);
            parallel.AdvanceTo(time);
            Checkpoint(parallel.State).ShouldBe(Checkpoint(serial.State));
        }
    }

    [Fact]
    [Trait("Category", "Equivalence")]
    public void A_delayed_command_matches_every_reference_tick_through_the_ramp_and_expiry()
    {
        City city = new TestCityBuilder().WithTransformer(0, 2).WithDevice(DeviceKind.Battery, [0]).Build();
        SimState actual = AtEquilibrium(city);
        SimState expected = AtEquilibrium(city);
        actual.DevicesWritable[0].StateOfChargeFractionWritable[0] = 0.5f;
        expected.DevicesWritable[0].StateOfChargeFractionWritable[0] = 0.5f;
        DeviceCommunications actualLink = new(actual, Seed);
        DeviceCommunications referenceLink = new(expected, Seed);
        uint device = city.Devices[0].DeviceIds[0];
        DeviceLinkProfile link = new(3, 3, AcknowledgementDelaySeconds: 2, RampKwPerSecond: 0.5f);
        actualLink.ConfigureDevice(device, link);
        referenceLink.ConfigureDevice(device, link);
        DeviceCommand command = new(10, device, 4, 14, -3);
        actualLink.Receive(command).ShouldBeTrue();
        referenceLink.Receive(command).ShouldBeTrue();
        EventDrivenEngine engine = new(actual, seed: Seed, utcOffsetSeconds: 0, communications: actualLink);
        ReferenceEngine reference = new(expected, seed: Seed, utcOffsetSeconds: 0, communications: referenceLink);

        bool exported = false;
        for (int time = 1; time <= 25; time++)
        {
            engine.AdvanceTo(time);
            reference.Step();
            Checkpoint(actual).ShouldBe(Checkpoint(expected));
            bool acknowledged = referenceLink.TryReadAcknowledgement(out DeviceAcknowledgement expectedAck);
            actualLink.TryReadAcknowledgement(out DeviceAcknowledgement actualAck).ShouldBe(acknowledged);
            if (acknowledged)
            {
                actualAck.ShouldBe(expectedAck);
            }

            exported |= actual.HomeNetKw[0] < 0f;
        }

        exported.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Equivalence")]
    public void Loading_a_checkpoint_restarts_the_calendar(bool previouslyAdvanced)
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.HeatPump, [0]).Build();
        SimState actual = AtEquilibrium(city);
        EventDrivenEngine engine = new(actual, seed: Seed, utcOffsetSeconds: 0);
        if (previouslyAdvanced)
        {
            engine.AdvanceTo(40);
            engine.HomeUpdates.ShouldBe(1);
        }

        SimState expected = AtEquilibrium(city);
        expected.SimTimeSeconds = 40;
        expected.HomeIndoorCWritable[0] = 16f;
        using MemoryStream snapshot = new(Checkpoint(expected));
        using BinaryReader reader = new(snapshot);
        actual.ReadCheckpoint(reader);

        new ReferenceEngine(expected, seed: Seed, utcOffsetSeconds: 0).Step();
        engine.AdvanceTo(41);
        Checkpoint(actual).ShouldBe(Checkpoint(expected));
    }

    [Fact]
    [Trait("Category", "Equivalence")]
    public void Restoring_an_earlier_checkpoint_reschedules_the_weather_boundary()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.SolarPv, [0]).Build();
        SolarAt600 weather = new();
        SimState actual = AtEquilibrium(city);
        EventDrivenEngine engine = new(actual, seed: Seed, utcOffsetSeconds: 0, weather: weather);
        engine.AdvanceTo(620);
        actual.HomeNetKw[0].ShouldBeLessThan(0f);

        SimState expected = AtEquilibrium(city);
        ReferenceEngine reference = new(expected, seed: Seed, utcOffsetSeconds: 0, weather: weather);
        reference.Run(599);
        using MemoryStream snapshot = new(Checkpoint(expected));
        using BinaryReader reader = new(snapshot);
        actual.ReadCheckpoint(reader);

        engine.AdvanceTo(600);
        actual.HomeNetKw[0].ShouldBe(0f);
        reference.Run(2);
        engine.AdvanceTo(601);
        actual.HomeNetKw[0].ShouldBeLessThan(0f);
        Checkpoint(actual).ShouldBe(Checkpoint(expected));
    }

    [Theory]
    [InlineData(135u, 1)]
    [InlineData(930u, 4)]
    [InlineData(4096u, 4)]
    [Trait("Category", "Property")]
    public void Scheduled_controls_preserve_every_metered_boundary(ulong seed, int workers)
    {
        City city = new TestCityBuilder().WithTransformer(0, 2).WithTransformer(1, 2)
            .WithDevice(DeviceKind.BaseLoad, [0, 1, 2, 3])
            .WithDevice(DeviceKind.Battery, [0, 2])
            .WithDevice(DeviceKind.EvCharger, [1, 3])
            .WithDevice(DeviceKind.SolarPv, [0, 1])
            .WithDevice(DeviceKind.WaterHeater, [0, 2])
            .WithDevice(DeviceKind.HeatPump, [1, 2, 3]).Build();
        SimState expected = AtEquilibrium(city);
        SimState actual = AtEquilibrium(city);
        float[] starting = [16f, 20.49f, 22f, 26.8f];
        starting.CopyTo(expected.HomeIndoorCWritable, 0);
        starting.CopyTo(actual.HomeIndoorCWritable, 0);
        foreach (DeviceState battery in expected.Devices.Concat(actual.Devices).Where(device => device.Kind == DeviceKind.Battery))
        {
            battery.StateOfChargeFractionWritable[0] = 0.20007f;
            battery.StateOfChargeFractionWritable[1] = 0.99995f;
        }

        GridBroadcasts inputs = new([new(16, -4f, -0.01f), new(43, 4f, 0.002f), new(120, null, 0)], 45);
        IWeatherSource weather = new MinuteWeather();
        const int Offset = (17 * 3600) + (14 * 60);
        ReferenceEngine reference = new(expected, maxDegreeOfParallelism: 1,
            seed: seed, utcOffsetSeconds: Offset, weather: weather, broadcasts: inputs);
        EventDrivenEngine events = new(actual, maxDegreeOfParallelism: workers,
            seed: seed, utcOffsetSeconds: Offset, weather: weather, broadcasts: inputs);
        for (int second = 1; second <= 185; second++)
        {
            reference.Step();
            events.AdvanceTo(second);
            Checkpoint(actual).ShouldBe(Checkpoint(expected), $"seed {seed}, second {second}");
        }

        events.Statistics.OccupancyEvaluations.ShouldBeLessThan(185 * city.HomeCount);
        events.Statistics.EvEvaluations.ShouldBeLessThan(185 * 2);
    }

    private sealed class MinuteWeather : IWeatherSource
    {
        public WeatherSample Sample(long simTimeSeconds) =>
            simTimeSeconds < 60 ? new WeatherSample(-10, simTimeSeconds * 5)
            : simTimeSeconds < 130 ? new WeatherSample(-10, 300)
            : new WeatherSample(28, 600);
    }

    [Fact]
    [Trait("Category", "Equivalence")]
    public void Moving_thermal_state_coasts_to_its_forecast_and_materializes_exact_checkpoints()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.HeatPump, [0]).Build();
        SimState actual = new(city);
        SimState expected = new(city);
        actual.HomeIndoorCWritable[0] = expected.HomeIndoorCWritable[0] = 18;
        CoolingWeather weather = new();
        EventDrivenEngine events = new(actual, seed: Seed, utcOffsetSeconds: 0, weather: weather);
        ReferenceEngine reference = new(expected, seed: Seed, utcOffsetSeconds: 0, weather: weather);
        bool moved = false;
        bool heated = false;
        foreach (int checkpoint in new[] { 1, 299, 300, 301, 800, 1600, 2600, 3600 })
        {
            reference.Run(checkpoint - (int)expected.SimTimeSeconds);
            events.AdvanceTo(checkpoint);
            Checkpoint(actual).ShouldBe(Checkpoint(expected), $"thermal weather scenario at {checkpoint}s");
            moved |= actual.HomeIndoorC[0] < 17.8f;
            heated |= actual.HomeHvacMode[0] == HvacMode.Heating;
        }

        moved.ShouldBeTrue();
        heated.ShouldBeTrue();
        events.HomeUpdates.ShouldBeLessThan(100);
    }

    private sealed class CoolingWeather : IEventWeatherSource
    {
        public WeatherSample Sample(long simTimeSeconds) => new(simTimeSeconds < 300 ? 9f : 5f, 0);
        public long NextChangeAfter(long simTimeSeconds) => simTimeSeconds < 300 ? 300 : long.MaxValue;
    }

    private static byte[] Checkpoint(SimState state)
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream);
        state.WriteCheckpoint(writer);
        return stream.ToArray();
    }

    private static SimState AtEquilibrium(City city)
    {
        SimState state = new(city) { OutdoorC = 20 };
        for (int home = 0; home < city.HomeCount; home++)
        {
            float internalGain = Occupancy.InternalGainKw(Seed, city.HomeIds[home], OccupancyProfile.NineToFive, 0, 0);
            state.HomeIndoorCWritable[home] = (float)ThermalModel.SteadyStateC(state.OutdoorC,
                internalGain, HomeArchetype.All[city.HomeArchetypeIndex[home]].ResistanceCPerKw);
        }

        return state;
    }

    private sealed class SolarAt600 : IEventWeatherSource
    {
        public WeatherSample Sample(long simTimeSeconds) => new(20, simTimeSeconds < 600 ? 0 : 500);

        public long NextChangeAfter(long simTimeSeconds) => simTimeSeconds < 600 ? 600 : long.MaxValue;
    }

    private sealed class CountingObserver : IGridObserver
    {
        internal int Steps { get; private set; }

        public void Observe(long stepEndSeconds, int stepSeconds, ReadOnlySpan<double> transformerKw,
            ReadOnlySpan<double> circuitKw, ReadOnlySpan<double> substationKw)
        {
            stepSeconds.ShouldBe(1);
            stepEndSeconds.ShouldBe(++Steps);
        }
    }
}
