using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

public sealed class PowerCutsTests
{
    private const int Homes = 20;

    [Fact]
    [Trait("Category", "Analytical")]
    public void Only_as_many_neighborhoods_are_cut_as_the_limit_needs()
    {
        // Four neighborhoods of 10 kW on a 30 kW circuit. Getting to 95% means losing 11.5 kW: two of them.
        PowerCuts cuts = new(Town(), [30f]);
        double[] neighborhoods = [10, 10, 10, 10];
        for (int second = 1; second < PowerCuts.GraceSeconds; second++)
        {
            cuts.Update(neighborhoods, [40], second, 1).ShouldBeFalse();
        }

        cuts.HomesOut.ShouldBe(0);
        cuts.Update(neighborhoods, [40], PowerCuts.GraceSeconds, 1).ShouldBeTrue();
        cuts.HomesOut.ShouldBe(10);
        Enumerable.Range(0, Homes).Where(cuts.IsOut).ShouldBe(Enumerable.Range(0, 10));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Sending_too_much_power_or_a_brief_peak_cuts_nobody()
    {
        PowerCuts cuts = new(Town(), [30f]);
        for (int second = 1; second <= 2000; second++)
        {
            double load = second % PowerCuts.GraceSeconds == 0 ? 30 : 40;
            cuts.Update([10, 10, 10, 10], [second < 1000 ? -40 : load], second, 1).ShouldBeFalse();
        }
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Cuts_last_an_hour_take_turns_and_leave_at_least_an_hour_between()
    {
        PowerCuts cuts = new(Town(), [30f]);
        long[] changed = new long[4];
        int[] times = new int[4];
        bool[] outNow = new bool[4];
        double[] loads = new double[4];
        for (long now = 1; now <= 6 * 3600; now++)
        {
            for (int n = 0; n < 4; n++)
            {
                loads[n] = outNow[n] ? 0 : 12;
            }

            cuts.Update(loads, [loads.Sum()], now, 1);
            for (int n = 0; n < 4; n++)
            {
                bool isOut = cuts.IsOut(n * 5);
                if (isOut == outNow[n])
                {
                    continue;
                }

                if (!isOut)
                {
                    (now - changed[n]).ShouldBe(PowerCuts.CutSeconds);
                }
                else if (times[n]++ > 0)
                {
                    (now - changed[n]).ShouldBeGreaterThanOrEqualTo(PowerCuts.CutSeconds);
                }

                outNow[n] = isOut;
                changed[n] = now;
            }
        }

        times.ShouldAllBe(count => count >= 2);
        (times.Max() - times.Min()).ShouldBeLessThanOrEqualTo(1);
    }

    [Fact]
    [Trait("Category", "Conservation")]
    public void Homes_without_power_use_supply_and_store_nothing()
    {
        SimState state = Hot(Town());
        PowerCuts cuts = new(state.City, [10f]);
        ReferenceEngine engine = new(state, powerCuts: cuts);
        while (cuts.HomesOut == 0)
        {
            engine.Step();
            state.SimTimeSeconds.ShouldBeLessThan(2 * 3600);
        }

        int[] dark = [.. Enumerable.Range(0, Homes).Where(cuts.IsOut)];
        dark.Length.ShouldBeLessThan(Homes);
        DeviceState batteries = state.Devices[1];
        int[] stores = [.. new[] { 1, 6, 11, 16 }.Select((home, row) => (home, row)).Where(item => cuts.IsOut(item.home)).Select(item => item.row)];
        float[] stored = [.. stores.Select(row => batteries.StateOfChargeFraction[row])];
        float[] indoor = [.. dark.Select(home => state.HomeIndoorC[home])];
        for (int second = 0; second < 1800; second++)
        {
            engine.Step();
            float[] net = state.HomeNetKw.ToArray();
            dark.Select(home => net[home]).ShouldAllBe(kw => kw == 0f);
            state.CircuitNetKw[0].ShouldBe(net.Sum(kw => (double)kw), 1e-4);
        }

        stores.Select(row => batteries.StateOfChargeFraction[row]).ShouldBe(stored);
        // With no cooling on a 40 °C day, every one of them gets warmer.
        dark.Select((home, i) => state.HomeIndoorC[home] - indoor[i]).ShouldAllBe(rise => rise > 0.1f);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [Trait("Category", "Equivalence")]
    public void Both_engines_cut_and_restore_the_same_homes(int threads)
    {
        SimState expected = Hot(Town());
        SimState actual = Hot(Town());
        PowerCuts expectedCuts = new(expected.City, [10f]);
        PowerCuts actualCuts = new(actual.City, [10f]);
        ReferenceEngine reference = new(expected, maxDegreeOfParallelism: 1, powerCuts: expectedCuts);
        EventDrivenEngine events = new(actual, maxDegreeOfParallelism: threads, powerCuts: actualCuts);
        HashSet<int> seen = [];
        for (int minute = 1; minute <= 150; minute++)
        {
            reference.Run(60);
            events.AdvanceTo(minute * 60);
            seen.Add(expectedCuts.HomesOut);
            actualCuts.HomesOut.ShouldBe(expectedCuts.HomesOut);
            actual.HomeNetKw.ToArray().ShouldBe(expected.HomeNetKw.ToArray(), $"minute {minute}");
            actual.HomeIndoorC.ToArray().ShouldBe(expected.HomeIndoorC.ToArray(), $"minute {minute}");
            foreach ((DeviceState a, DeviceState e) in actual.Devices.Zip(expected.Devices))
            {
                a.PowerKw.ToArray().ShouldBe(e.PowerKw.ToArray());
                a.TemperatureC.ToArray().ShouldBe(e.TemperatureC.ToArray());
                a.StateOfChargeFraction.ToArray().ShouldBe(e.StateOfChargeFraction.ToArray());
            }
        }

        seen.Count.ShouldBeGreaterThan(1);
    }

    private static SimState Hot(City city) => new(city, 0.5f) { OutdoorC = 40f, IrradianceWPerM2 = 500f };

    private static City Town()
    {
        int[] all = [.. Enumerable.Range(0, Homes)];
        TestCityBuilder town = new();
        for (int neighborhood = 0; neighborhood < 4; neighborhood++)
        {
            town.WithTransformer(0, 5);
        }

        return town.WithDevice(DeviceKind.BaseLoad, all).WithDevice(DeviceKind.Battery, [1, 6, 11, 16])
            .WithDevice(DeviceKind.HeatPump, all).WithDevice(DeviceKind.WaterHeater, all)
            .WithDevice(DeviceKind.SolarPv, [0, 7]).Build();
    }
}
