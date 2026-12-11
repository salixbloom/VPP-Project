using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Sim.Core.Thermal;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// The engine actually driving 1.3's thermal model and 1.4's devices - the integration that 1.3 and
/// 1.4 each deferred and that nothing previously asserted.
/// <para>
/// Until this landed, the reference engine's steps 3 and 5 were stubs: device power was whatever a
/// test wrote and no home had a temperature. Every conservation and determinism property in 1.2 was
/// therefore true of an engine that computed nothing. These tests are what distinguish "the
/// aggregation is correct" from "the simulation runs".
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class EngineWiringTests
{
    /// <summary>A city with every device kind that the engine currently models.</summary>
    private static City MixedCity()
    {
        TestCityBuilder builder = new();
        builder.WithSubstations(1);

        for (int circuit = 0; circuit < 3; circuit++)
        {
            for (int transformer = 0; transformer < 2; transformer++)
            {
                builder.WithTransformer(circuit, 4);
            }
        }

        // 24 homes. Base load everywhere; the rest on overlapping subsets so homes differ.
        int[] all = [.. Enumerable.Range(0, 24)];

        return builder
            .WithDevice(DeviceKind.BaseLoad, all)
            .WithDevice(DeviceKind.HeatPump, [.. all.Where(h => h % 2 == 0)])
            .WithDevice(DeviceKind.SolarPv, [.. all.Where(h => h % 3 == 0)])
            .WithDevice(DeviceKind.Battery, [.. all.Where(h => h % 4 == 0)])
            .WithDevice(DeviceKind.WaterHeater, [.. all.Where(h => h % 5 == 0)])
            .Build();
    }

    [Fact]
    public void Every_home_has_an_archetype_and_a_starting_temperature()
    {
        City city = MixedCity();
        SimState state = new(city);

        city.HomeArchetypeIndex.Length.ShouldBe(city.HomeCount);

        for (int home = 0; home < city.HomeCount; home++)
        {
            city.HomeArchetypeIndex[home].ShouldBeInRange(0, HomeArchetype.All.Length - 1);

            // Seeded at the archetype's comfort setpoint, not at zero: a run must not open with
            // every home in a recovery transient.
            state.HomeIndoorC[home].ShouldBeInRange(15f, 25f);
        }
    }

    [Fact]
    public void A_cold_day_produces_heating_load_without_any_injected_power()
    {
        City city = MixedCity();
        SimState state = new(city)
        {
            OutdoorC = -8f,
            IrradianceWPerM2 = 0f,   // night
        };

        ReferenceEngine engine = new(state, seed: 42);

        // Four hours at one-minute steps from 06:00 local, which spans the morning comfort window
        // and the start of the away setback.
        state.SimTimeSeconds = 14 * 3600;   // 06:00 local at the -8 h default offset

        int heatPumpTable = TableIndex(city, DeviceKind.HeatPump);

        // ENERGY over the run, not power at the final instant. The first version of this test
        // sampled the last step and failed: by 10:00 local the homes are in the away setback and
        // coasting, so HVAC is legitimately off at that moment. Sampling an instant of a
        // thermostatically cycled load tells you about the instant, not the load.
        double hvacKwh = 0.0;
        double cityKwh = 0.0;

        for (int step = 0; step < 240; step++)
        {
            engine.Step(60);

            foreach (float power in state.Devices[heatPumpTable].PowerKw)
            {
                power.ShouldBeGreaterThanOrEqualTo(0f, "HVAC only ever draws");
                hvacKwh += power / 60.0;
            }

            for (int home = 0; home < city.HomeCount; home++)
            {
                cityKwh += state.HomeNetKw[home] / 60.0;
            }
        }

        // Nothing was injected. Every kilowatt-hour here came from a model.
        cityKwh.ShouldBeGreaterThan(
            0.0, "a cold night with no sun must produce net import across the city");

        hvacKwh.ShouldBeGreaterThan(
            1.0, "heat pumps should do real work over four hours at -8 C");

        // And the homes must still be habitable: the thermal model ran rather than diverging.
        for (int home = 0; home < city.HomeCount; home++)
        {
            state.HomeIndoorC[home].ShouldBeInRange(
                5f, 30f, $"home {home} left a plausible temperature range");
        }
    }

    [Fact]
    public void Sunshine_turns_homes_with_pv_into_exporters()
    {
        City city = MixedCity();

        double NetWithIrradiance(float irradiance)
        {
            SimState state = new(city)
            {
                OutdoorC = 18f,       // mild: little heating, no cooling
                IrradianceWPerM2 = irradiance,
            };

            state.SimTimeSeconds = 20 * 3600;   // midday local
            new ReferenceEngine(state, seed: 7).Run(stepCount: 10, stepSeconds: 60);

            double total = 0.0;
            for (int home = 0; home < city.HomeCount; home++)
            {
                total += state.HomeNetKw[home];
            }

            return total;
        }

        double dark = NetWithIrradiance(0f);
        double sunny = NetWithIrradiance(1000f);

        sunny.ShouldBeLessThan(dark, "full sun must reduce the city's net import");

        // And by a real margin, not a rounding difference - the strictness guard that the last two
        // items both needed.
        (dark - sunny).ShouldBeGreaterThan(5.0, "PV should contribute kilowatts, not noise");
    }

    [Fact]
    public void The_battery_absorbs_a_surplus_rather_than_exporting_it()
    {
        City city = MixedCity();
        SimState state = new(city)
        {
            OutdoorC = 18f,
            IrradianceWPerM2 = 1000f,
        };

        state.SimTimeSeconds = 20 * 3600;
        new ReferenceEngine(state, seed: 11).Run(stepCount: 30, stepSeconds: 60);

        int batteryTable = TableIndex(city, DeviceKind.Battery);
        ReadOnlySpan<float> batteryPower = state.Devices[batteryTable].PowerKw;
        ReadOnlySpan<float> charge = state.Devices[batteryTable].StateOfChargeFraction;

        bool anyCharging = false;
        for (int i = 0; i < batteryPower.Length; i++)
        {
            if (batteryPower[i] > 0.01f)
            {
                anyCharging = true;
            }

            // State of charge must stay a fraction, whatever happened.
            charge[i].ShouldBeInRange(0f, 1f);
        }

        anyCharging.ShouldBeTrue(
            "a home exporting PV should be charging its battery under self-consumption");
    }

    [Fact]
    public void Aggregates_still_reconcile_with_every_model_live()
    {
        // 1.2's conservation property, re-asserted against a running simulation rather than
        // against injected values. This is the assertion that would catch the engine wiring
        // breaking the aggregation it was threaded through.
        City city = MixedCity();
        SimState state = new(city)
        {
            OutdoorC = -2f,
            IrradianceWPerM2 = 300f,
        };

        new ReferenceEngine(state, seed: 99).Run(stepCount: 60, stepSeconds: 60);

        // Home net load equals the sum of its devices.
        double[] expected = new double[city.HomeCount];
        for (int t = 0; t < city.Devices.Count; t++)
        {
            ReadOnlySpan<int> homes = city.Devices[t].HomeIndices;
            ReadOnlySpan<float> power = state.Devices[t].PowerKw;

            for (int i = 0; i < homes.Length; i++)
            {
                expected[homes[i]] += power[i];
            }
        }

        for (int home = 0; home < city.HomeCount; home++)
        {
            Tolerance.ShouldBeClose(
                expected[home], state.HomeNetKw[home], $"home {home} net load", relative: 1e-5);
        }

        // Substation total equals the sum of every home.
        double cityTotal = 0.0;
        for (int home = 0; home < city.HomeCount; home++)
        {
            cityTotal += state.HomeNetKw[home];
        }

        double substationTotal = 0.0;
        for (int s = 0; s < city.SubstationCount; s++)
        {
            substationTotal += state.SubstationNetKw[s];
        }

        Tolerance.ShouldBeClose(cityTotal, substationTotal, "substation total", relative: 1e-9);
    }

    /// <summary>
    /// The property the whole wiring risked: decision 0008's thread-count independence must still
    /// hold now that the live models draw randomness inside the parallel phase.
    /// <para>
    /// This is the reason 1.5 was done before the wiring. A sequential generator here would have
    /// produced results that depended on the order regions happened to run, and the failure would
    /// have surfaced as an occasional hash mismatch rather than as an obvious bug.
    /// </para>
    /// </summary>
    [Fact]
    [Trait("Category", "Determinism")]
    public void Live_models_still_give_identical_results_at_any_thread_count()
    {
        City city = MixedCity();

        string Run(int threads, int pieces)
        {
            SimState state = new(city)
            {
                OutdoorC = -5f,
                IrradianceWPerM2 = 200f,
            };

            RegionPartition partition = pieces == 1
                ? RegionPartition.PerCircuit(city)
                : RegionPartition.SplitCircuits(city, pieces);

            ReferenceEngine engine = new(state, partition, threads, seed: 2024);

            List<double> checkpoints = [];
            for (int step = 0; step < 20; step++)
            {
                engine.Step(60);

                for (int home = 0; home < city.HomeCount; home++)
                {
                    checkpoints.Add(state.HomeNetKw[home]);
                    checkpoints.Add(state.HomeIndoorC[home]);
                }

                for (int s = 0; s < city.SubstationCount; s++)
                {
                    checkpoints.Add(state.SubstationNetKw[s]);
                }
            }

            return GoldenFile.HashCheckpoints(checkpoints);
        }

        string reference = Run(threads: 1, pieces: 1);

        foreach (int threads in new[] { 2, 4, Environment.ProcessorCount, -1 })
        {
            Run(threads, pieces: 1).ShouldBe(
                reference, $"results differed at {threads} threads");
        }

        // And under a different partition, which is the metamorphic half: splitting circuits must
        // not change anything either.
        Run(threads: -1, pieces: 2).ShouldBe(
            reference, "splitting circuits into more regions changed the result");
    }

    private static int TableIndex(City city, DeviceKind kind)
    {
        for (int t = 0; t < city.Devices.Count; t++)
        {
            if (city.Devices[t].Kind == kind)
            {
                return t;
            }
        }

        throw new ArgumentException($"No {kind} table in this city.", nameof(kind));
    }
}
