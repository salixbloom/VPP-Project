using CsCheck;
using Shouldly;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Xunit;

namespace Sim.CityBuilder.Tests;

/// <summary>
/// The topology invariants from <c>PLAN.md</c> 1.1, as property tests over generated parameters.
/// <para>
/// These are properties rather than examples because the arithmetic that distributes homes across
/// circuits and transformers is where this code is most likely to be subtly wrong: integer division
/// loses remainders, and a city that is short by three homes out of a million looks perfectly
/// healthy. Generated parameter sets hit the awkward divisibility cases that a hand-picked 1,000 /
/// 4 / 10 / 30 never would.
/// </para>
/// </summary>
[Trait("Category", "Property")]
public sealed class CityTopologyTests
{
    /// <summary>
    /// Parameter sets that are valid by construction - capacity is derived from the home count
    /// rather than drawn independently, so the generator is exercised instead of its validation.
    /// Sizes stay small so a failing case shrinks to something readable.
    /// </summary>
    private static Gen<CityParameters> Parameters =>
        Gen.Select(
            Gen.Int[1, 400],      // homes
            Gen.Int[1, 8],        // circuits
            Gen.Int[1, 6],        // transformers per circuit
            Gen.Int[1, 4],        // substations
            Gen.UInt[1, 1000])    // seed
        .Select(t =>
        {
            int homes = t.Item1;
            int circuits = t.Item2;
            int transformersPerCircuit = t.Item3;

            // Substations cannot exceed circuits (decision 0006: every substation needs a circuit).
            int substations = Math.Min(t.Item4, circuits);

            // Size homes-per-transformer so capacity always covers the home count. Without this the
            // generator would mostly be handed invalid input and these tests would become tests of
            // Validate() instead of tests of the topology.
            int perTransformer = (homes / (circuits * transformersPerCircuit)) + 1;

            return new CityParameters(
                HomeCount: homes,
                SubstationCount: substations,
                CircuitCount: circuits,
                TransformersPerCircuit: transformersPerCircuit,
                HomesPerTransformer: perTransformer,
                Adoption: AdoptionRates.Default,
                Seed: t.Item5);
        });

    /// <summary>
    /// <c>PLAN.md</c> 1.1: "every home belongs to exactly one transformer, every transformer to one
    /// circuit, every circuit to one substation."
    /// <para>
    /// "Exactly one" is checked in both directions: every home names a valid parent, and the
    /// parents' own ranges account for every home exactly once. One direction alone would miss a
    /// home claimed by two transformers.
    /// </para>
    /// </summary>
    [Fact]
    public void Every_child_belongs_to_exactly_one_parent()
    {
        Parameters.Sample(p =>
        {
            City city = CityGenerator.Generate(p);

            city.HomeCount.ShouldBe(p.HomeCount, "home count is authoritative");
            city.CircuitCount.ShouldBe(p.CircuitCount);
            city.TransformerCount.ShouldBe(p.CircuitCount * p.TransformersPerCircuit);
            city.SubstationCount.ShouldBe(p.SubstationCount);

            // Every home names a transformer and a circuit that exist.
            for (int home = 0; home < city.HomeCount; home++)
            {
                int transformer = city.HomeTransformerIndex[home];
                int circuit = city.HomeCircuitIndex[home];

                transformer.ShouldBeInRange(0, city.TransformerCount - 1);
                circuit.ShouldBeInRange(0, city.CircuitCount - 1);

                // The two must agree: a home's circuit has to be its transformer's circuit, or the
                // hierarchy is not a tree and aggregation would double-count.
                city.TransformerCircuitIndex[transformer].ShouldBe(
                    circuit,
                    $"home {home}'s circuit must be its transformer's circuit");
            }

            // Every transformer names a circuit that exists, and every circuit a substation.
            for (int t = 0; t < city.TransformerCount; t++)
            {
                city.TransformerCircuitIndex[t].ShouldBeInRange(0, city.CircuitCount - 1);
            }

            for (int c = 0; c < city.CircuitCount; c++)
            {
                city.CircuitSubstationIndex[c].ShouldBeInRange(0, city.SubstationCount - 1);
            }

            // Every substation has at least one circuit. A substation with none is representable
            // but meaningless, and it would mean the "exactly one parent" mapping is not onto.
            bool[] substationUsed = new bool[city.SubstationCount];
            for (int c = 0; c < city.CircuitCount; c++)
            {
                substationUsed[city.CircuitSubstationIndex[c]] = true;
            }

            for (int s = 0; s < substationUsed.Length; s++)
            {
                substationUsed[s].ShouldBeTrue($"substation {s} has no circuits");
            }
        });
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.1: "region ranges are contiguous, non-overlapping and cover all homes."
    /// <para>
    /// This is the invariant decision 0006's parallel decomposition depends on: if a circuit's homes
    /// were not one contiguous block, a worker could not own a range, and 1.2's lock-free
    /// <c>Parallel.For</c> would be unsound. Checking it here is what makes that safe to rely on.
    /// </para>
    /// </summary>
    [Fact]
    public void Region_ranges_tile_the_home_array()
    {
        Parameters.Sample(p =>
        {
            City city = CityGenerator.Generate(p);

            AssertRangesTile(city.CircuitRanges, city.HomeCount, "circuit");
            AssertRangesTile(city.TransformerRanges, city.HomeCount, "transformer");

            // Each home inside a circuit's range must actually report that circuit. Tiling alone
            // would be satisfied by ranges that cover the array while pointing at the wrong homes.
            for (int c = 0; c < city.CircuitCount; c++)
            {
                RegionRange range = city.CircuitRanges[c];
                for (int home = range.Start; home < range.End; home++)
                {
                    city.HomeCircuitIndex[home].ShouldBe(
                        c, $"home {home} lies in circuit {c}'s range");
                }
            }

            for (int t = 0; t < city.TransformerCount; t++)
            {
                RegionRange range = city.TransformerRanges[t];
                for (int home = range.Start; home < range.End; home++)
                {
                    city.HomeTransformerIndex[home].ShouldBe(
                        t, $"home {home} lies in transformer {t}'s range");
                }
            }
        });
    }

    private static void AssertRangesTile(
        ReadOnlySpan<RegionRange> ranges, int homeCount, string level)
    {
        int expectedStart = 0;
        int covered = 0;

        for (int i = 0; i < ranges.Length; i++)
        {
            RegionRange range = ranges[i];

            range.Count.ShouldBeGreaterThanOrEqualTo(0, $"{level} {i} has a negative count");

            // Contiguous AND non-overlapping in one assertion: each range must start exactly where
            // the previous ended. A gap or an overlap both fail here, which is why the ranges are
            // half-open.
            range.Start.ShouldBe(
                expectedStart,
                $"{level} {i} must start where {level} {i - 1} ended");

            range.End.ShouldBeLessThanOrEqualTo(homeCount, $"{level} {i} runs past the last home");

            expectedStart = range.End;
            covered += range.Count;
        }

        covered.ShouldBe(homeCount, $"{level} ranges must cover every home exactly once");
        expectedStart.ShouldBe(homeCount, $"{level} ranges must end at the last home");
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.1: "device adoption counts match the requested rates within tolerance."
    /// <para>
    /// The tolerance is a statistical bound, not a guess. Adoption is an independent Bernoulli draw
    /// per home, so the count is binomial with standard deviation <c>sqrt(n p (1-p))</c>; four of
    /// those plus a small absolute allowance makes a false failure vanishingly unlikely while still
    /// catching a wrong rate. A fixed percentage tolerance would be far too tight for 50 homes and
    /// far too loose for 50,000.
    /// </para>
    /// </summary>
    [Fact]
    public void Device_adoption_matches_the_requested_rates()
    {
        // A fixed, larger city: the bound is only meaningful with enough homes for the normal
        // approximation to hold, and these counts are what the tolerance is derived from.
        const int Homes = 20_000;

        Gen.UInt[1, 50].Sample(seed =>
        {
            var p = new CityParameters(
                HomeCount: Homes,
                SubstationCount: 2,
                CircuitCount: 10,
                TransformersPerCircuit: 20,
                HomesPerTransformer: 120,
                Adoption: AdoptionRates.Default,
                Seed: seed);

            City city = CityGenerator.Generate(p);

            AssertAdoption(city, DeviceKind.Battery, p.Adoption.Battery, Homes);
            AssertAdoption(city, DeviceKind.EvCharger, p.Adoption.EvCharger, Homes);
            AssertAdoption(city, DeviceKind.SolarPv, p.Adoption.SolarPv, Homes);
            AssertAdoption(city, DeviceKind.HeatPump, p.Adoption.HeatPump, Homes);
            AssertAdoption(city, DeviceKind.WaterHeater, p.Adoption.WaterHeater, Homes);

            // Base load is not subject to a rate: every home has exactly one.
            Table(city, DeviceKind.BaseLoad).Count.ShouldBe(Homes);
        },
        iter: 20);
    }

    private static void AssertAdoption(City city, DeviceKind kind, double rate, int homes)
    {
        int actual = Table(city, kind).Count;
        double expected = rate * homes;
        double sigma = Math.Sqrt(homes * rate * (1.0 - rate));
        double allowed = (4.0 * sigma) + 1.0;

        Math.Abs(actual - expected).ShouldBeLessThanOrEqualTo(
            allowed,
            $"{kind}: expected about {expected:F0} of {homes} homes at rate {rate}, got {actual} " +
            $"(allowed +/-{allowed:F1}, which is 4 sigma)");
    }

    /// <summary>
    /// Each home appears at most once per device table, and every device's home index is valid.
    /// Without this, a duplicate would inflate adoption counts and give a home two batteries.
    /// </summary>
    [Fact]
    public void A_home_has_at_most_one_device_of_each_kind()
    {
        Parameters.Sample(p =>
        {
            City city = CityGenerator.Generate(p);

            foreach (DeviceTable table in city.Devices)
            {
                bool[] seen = new bool[city.HomeCount];
                int previous = -1;

                for (int i = 0; i < table.Count; i++)
                {
                    int home = table.HomeIndices[i];

                    home.ShouldBeInRange(0, city.HomeCount - 1);
                    seen[home].ShouldBeFalse($"home {home} has two {table.Kind} devices");
                    seen[home] = true;

                    // Ascending order is part of the layout contract: a sweep over a device table
                    // is meant to touch the home arrays in increasing order.
                    home.ShouldBeGreaterThan(previous, $"{table.Kind} home indices must ascend");
                    previous = home;
                }
            }
        });
    }

    /// <summary>
    /// Device ids are unique across the whole city, not merely within a table.
    /// <c>DeviceInfo.device_id</c> is city-wide, so a collision would make two devices
    /// indistinguishable on the wire.
    /// </summary>
    [Fact]
    public void Device_ids_are_unique_across_the_city()
    {
        Parameters.Sample(p =>
        {
            City city = CityGenerator.Generate(p);

            HashSet<uint> ids = [];

            foreach (DeviceTable table in city.Devices)
            {
                for (int i = 0; i < table.Count; i++)
                {
                    uint id = table.DeviceIds[i];
                    id.ShouldNotBe(0u, "zero is reserved for 'unset' on the wire");
                    ids.Add(id).ShouldBeTrue($"device id {id} is used twice");
                }
            }

            ids.Count.ShouldBe(city.DeviceCount);
        });
    }

    /// <summary>Home ids are unique, 1-based and ascending.</summary>
    [Fact]
    public void Home_ids_are_unique_and_one_based()
    {
        Parameters.Sample(p =>
        {
            City city = CityGenerator.Generate(p);

            for (int home = 0; home < city.HomeCount; home++)
            {
                city.HomeIds[home].ShouldBe((uint)(home + 1));
            }
        });
    }

    private static DeviceTable Table(City city, DeviceKind kind) =>
        city.Devices.Single(t => t.Kind == kind);
}
