using Shouldly;
using Xunit;

namespace Contracts.Tests;

[Trait("Category", "Unit")]
public sealed class CityLayoutTests
{
    [Fact]
    public void Single_circuit_single_home_sits_at_the_inset_corner()
    {
        (float x, float y) = CityLayout.PositionOf(circuitRank: 0, circuitCount: 1, rankInCircuit: 0, countInCircuit: 1);

        x.ShouldBe(0.1f, 0.0001f);
        y.ShouldBe(0.1f, 0.0001f);
    }

    [Fact]
    public void Same_inputs_always_produce_the_same_point()
    {
        (float x1, float y1) = CityLayout.PositionOf(3, 10, 2, 5);
        (float x2, float y2) = CityLayout.PositionOf(3, 10, 2, 5);

        x1.ShouldBe(x2);
        y1.ShouldBe(y2);
    }

    [Theory]
    [InlineData(0, 1, 0, 1)]
    [InlineData(0, 7, 0, 1)]
    [InlineData(6, 7, 3, 4)]
    [InlineData(99, 100, 24, 25)]
    public void Position_always_lands_inside_the_unit_square(int circuitRank, int circuitCount, int homeRank, int homeCount)
    {
        (float x, float y) = CityLayout.PositionOf(circuitRank, circuitCount, homeRank, homeCount);

        x.ShouldBeInRange(0f, 1f);
        y.ShouldBeInRange(0f, 1f);
    }

    [Fact]
    public void Distinct_homes_in_the_same_circuit_do_not_collide()
    {
        const int HomeCount = 9;
        var points = new HashSet<(float X, float Y)>();

        for (int rank = 0; rank < HomeCount; rank++)
        {
            points.Add(CityLayout.PositionOf(circuitRank: 0, circuitCount: 1, rank, HomeCount));
        }

        points.Count.ShouldBe(HomeCount);
    }

    [Fact]
    public void Distinct_circuits_do_not_collide()
    {
        const int CircuitCount = 9;
        var points = new HashSet<(float X, float Y)>();

        for (int rank = 0; rank < CircuitCount; rank++)
        {
            points.Add(CityLayout.PositionOf(rank, CircuitCount, rankInCircuit: 0, countInCircuit: 1));
        }

        points.Count.ShouldBe(CircuitCount);
    }

    [Fact]
    public void Rejects_non_positive_circuit_count() =>
        Should.Throw<ArgumentOutOfRangeException>(() => CityLayout.PositionOf(0, 0, 0, 1));

    [Fact]
    public void Rejects_non_positive_home_count() =>
        Should.Throw<ArgumentOutOfRangeException>(() => CityLayout.PositionOf(0, 1, 0, 0));
}
