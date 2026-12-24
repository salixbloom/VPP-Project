using Shouldly;
using Sim.Core.Cities;
using Xunit;

namespace Sim.CityBuilder.Tests;

/// <summary>Homes on real parcels, in circuits grown outward from central homes (decision 0086).</summary>
public sealed class HomePlacementTests
{
    [Fact]
    [Trait("Category", "Determinism")]
    public void The_same_seed_places_the_same_homes_and_another_seed_does_not()
    {
        HomePlacement first = HomePlacement.Create(2_000, 6, 30, seed: 1);
        HomePlacement again = HomePlacement.Create(2_000, 6, 30, seed: 1);
        again.X.ShouldBe(first.X);
        again.Y.ShouldBe(first.Y);
        again.CircuitHomes.ShouldBe(first.CircuitHomes);
        HomePlacement.Create(2_000, 6, 30, seed: 2).X.ShouldNotBe(first.X);
    }

    [Theory]
    [Trait("Category", "Property")]
    [InlineData(1, 1)]
    [InlineData(7, 7)]
    [InlineData(1_000, 2)]
    [InlineData(20_000, 40)]
    public void Every_home_has_its_own_parcel_and_every_circuit_has_a_home(int homes, int circuits)
    {
        HomePlacement placed = HomePlacement.Create(homes, circuits, 30, seed: 3);

        placed.X.Zip(placed.Y).Distinct().Count().ShouldBe(homes);
        placed.X.Concat(placed.Y).ShouldAllBe(value => value >= 0f && value <= 1f);
        placed.CircuitHomes.Length.ShouldBe(circuits);
        placed.CircuitHomes.ShouldAllBe(count => count > 0);
        placed.CircuitHomes.Sum().ShouldBe(homes);
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Every_parcel_can_be_used_but_no_more()
    {
        HomePlacement.ParcelCount.ShouldBeGreaterThan(75_000);
        HomePlacement.Create(HomePlacement.ParcelCount, 1, 30, seed: 1).X.Length.ShouldBe(HomePlacement.ParcelCount);
        Should.Throw<ArgumentOutOfRangeException>(() => HomePlacement.Create(HomePlacement.ParcelCount + 1, 1, 30, seed: 1));
        Should.Throw<ArgumentOutOfRangeException>(() => HomePlacement.Create(3, 4, 30, seed: 1));
    }

    [Fact]
    [Trait("Category", "Analytical")]
    public void A_home_two_circuits_reach_together_joins_the_lower_numbered_one()
    {
        // Radii grow 5 cells at a time from 0 and 100. The home at 50 is reached by both on step 10.
        // The one at 52 is reached by the second circuit on step 10 and by the first only on step 11.
        HomePlacement.Cell[] homes = [new(0, 0), new(100, 0), new(50, 0), new(52, 0), new(60, 0), new(0, 45), new(100, 45)];

        List<int>[] circuits = HomePlacement.Grow(homes, [new(0, 0), new(100, 0)]);

        circuits[0].ShouldBe([0, 2, 5]);
        circuits[1].ShouldBe([1, 3, 4, 6]);

        // 49 cells from circuit 1 and 47 from circuit 2 are both step 10, so nearness does not decide it.
        HomePlacement.Grow([new(49, 0)], [new(0, 0), new(96, 0)])[0].ShouldBe([0]);
    }

    [Fact]
    [Trait("Category", "Equivalence")]
    public void Circuits_match_growing_every_radius_step_by_step()
    {
        HomePlacement.Cell[] homes = [.. Enumerable.Range(0, 900).Select(index => new HomePlacement.Cell(
            SplitMix64.NextInt(7, 1, (ulong)index, 400), SplitMix64.NextInt(7, 2, (ulong)index, 400)))];
        HomePlacement.Cell[] centers = [homes[5], homes[50], homes[500], homes[700]];
        int[] owner = [.. homes.Select(_ => -1)];
        for (int radius = 0; owner.Contains(-1); radius += 5)
        {
            for (int circuit = 0; circuit < centers.Length; circuit++)
            {
                for (int home = 0; home < homes.Length; home++)
                {
                    long east = homes[home].East - centers[circuit].East;
                    long south = homes[home].South - centers[circuit].South;
                    if (owner[home] < 0 && (east * east) + (south * south) <= (long)radius * radius)
                    {
                        owner[home] = circuit;
                    }
                }
            }
        }

        List<int>[] circuits = HomePlacement.Grow(homes, centers);
        for (int circuit = 0; circuit < centers.Length; circuit++)
        {
            circuits[circuit].ShouldBe(Enumerable.Range(0, homes.Length).Where(home => owner[home] == circuit));
        }
    }

    [Fact]
    [Trait("Category", "Property")]
    public void A_placed_city_keeps_its_circuits_and_puts_neighbors_on_one_transformer()
    {
        const int Limit = 30;
        HomePlacement placed = HomePlacement.Create(20_000, 12, Limit, seed: 1);
        City city = CityGenerator.Generate(CityParameters.Small with
        {
            HomeCount = 20_000,
            CircuitCount = 12,
            HomesPerTransformer = Limit,
            CircuitHomes = placed.CircuitHomes,
        });

        city.CircuitRanges.ToArray().Select(range => range.Count).ShouldBe(placed.CircuitHomes);
        RegionRange[] transformers = city.TransformerRanges.ToArray();
        transformers.ShouldAllBe(range => range.Count > 0 && range.Count <= Limit);
        transformers.Sum(range => range.Count).ShouldBe(20_000);
        for (int transformer = 0; transformer < transformers.Length; transformer++)
        {
            int circuit = city.TransformerCircuitIndex[transformer];
            for (int home = transformers[transformer].Start; home < transformers[transformer].End; home++)
            {
                city.HomeCircuitIndex[home].ShouldBe(circuit);
                city.HomeTransformerIndex[home].ShouldBe(transformer);
            }
        }

        double transformerKm = transformers.Average(Span);
        double circuitKm = city.CircuitRanges.ToArray().Average(Span);
        transformerKm.ShouldBeLessThan(circuitKm / 5);

        double Span(RegionRange range) => HomePlacement.MapKm * Math.Max(Width(placed.X, range), Width(placed.Y, range));

        static double Width(float[] positions, RegionRange range)
        {
            float[] members = [.. positions.Skip(range.Start).Take(range.Count)];
            return members.Max() - members.Min();
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(500, 499)]
    [InlineData(1_000, 0)]
    public void Circuit_sizes_that_do_not_cover_the_city_are_rejected(int first, int second) =>
        Should.Throw<ArgumentException>(() => CityGenerator.Generate(CityParameters.Small with { CircuitCount = 2, CircuitHomes = [first, second] }));
}
