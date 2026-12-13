using Shouldly;
using Sim.Core.Cities;
using Tests.Shared;
using Xunit;

namespace Sim.Grid.Tests;

public sealed class GridRatingsTests
{
    private const string Sidecar = """
        level,id,parent_id,first_child_id,child_count,design_kw,rating_kw
        transformer,1,1,1,1,50,75
        transformer,2,1,2,2,70,100
        transformer,3,2,4,1,40,50
        circuit,1,1,1,2,120,200
        circuit,2,2,3,1,40,100
        substation,1,0,1,1,120,300
        substation,2,0,2,1,40,250
        """;

    [Fact]
    [Trait("Category", "Unit")]
    public void Loads_ratings_in_the_same_order_as_city_aggregation()
    {
        WithFile(Sidecar, path =>
        {
            GridRatings ratings = GridRatings.Load(CreateCity(), path);
            ratings.Transformers.ToArray().ShouldBe([75f, 100f, 50f]);
            ratings.Circuits.ToArray().ShouldBe([200f, 100f]);
            ratings.Substations.ToArray().ShouldBe([300f, 250f]);
        });
    }

    [Theory]
    [InlineData("level,id", "name,id", "header")]
    [InlineData("transformer,1,1,1,1,50,75", "transformer,2,1,1,1,50,75", "transformer 1")]
    [InlineData("transformer,2,1,2,2,70,100", "transformer,2,2,2,2,70,100", "transformer 2")]
    [InlineData("transformer,2,1,2,2,70,100", "transformer,2,1,1,2,70,100", "transformer 2")]
    [InlineData("circuit,1,1,1,2,120,200", "circuit,1,1,1,1,120,200", "circuit 1")]
    [InlineData("substation,2,0,2,1,40,250", "substation,2,1,2,1,40,250", "substation 2")]
    [InlineData("substation,2,0,2,1,40,250", "substation,2,0,2,1,40,NaN", "positive and finite")]
    [InlineData("substation,2,0,2,1,40,250", "substation,2,0,2,1,40,0", "positive and finite")]
    [InlineData("substation,2,0,2,1,40,250", "substation,2,0,2,1,40,bad", "positive and finite")]
    [InlineData("substation,2,0,2,1,40,250", "substation,2,0,2,1,40,250\nunexpected", "extra rows")]
    [Trait("Category", "Unit")]
    public void Rejects_malformed_or_different_topology(string original, string replacement, string diagnostic)
    {
        Sidecar.ShouldContain(original);
        WithFile(Sidecar.Replace(original, replacement, StringComparison.Ordinal), path =>
            Should.Throw<FormatException>(() => GridRatings.Load(CreateCity(), path))
                .Message.ShouldContain(diagnostic));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Explicit_ratings_are_immutable_and_must_be_finite_and_positive()
    {
        float[] transformer = [5];
        GridRatings ratings = new(transformer, [10], [20]);
        transformer[0] = 20;
        ratings.Transformers[0].ShouldBe(5f);
        Should.Throw<ArgumentException>(() => new GridRatings([0], [], []));
        Should.Throw<ArgumentException>(() => new GridRatings([], [-5], []));
        Should.Throw<ArgumentException>(() => new GridRatings([], [], [float.PositiveInfinity]));
    }

    private static City CreateCity() => new TestCityBuilder().WithSubstations(2)
        .WithTransformer(0, 1)
        .WithTransformer(0, 2)
        .WithTransformer(1, 1)
        .Build();

    private static void WithFile(string text, Action<string> action)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, text);
            action(path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
