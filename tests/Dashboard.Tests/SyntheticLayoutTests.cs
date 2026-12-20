using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class SyntheticLayoutTests
{
    private readonly SyntheticLayout _layout = new();

    [Fact]
    public void Single_circuit_single_device_sits_at_the_inset_corner()
    {
        (float x, float y) = _layout.PositionOf(
            circuitId: 1, circuitRank: 0, circuitCount: 1, deviceRankInCircuit: 0, deviceCountInCircuit: 1);

        x.ShouldBe(0.1f, 0.0001f);
        y.ShouldBe(0.1f, 0.0001f);
    }

    [Fact]
    public void Same_inputs_always_produce_the_same_point()
    {
        (float x1, float y1) = _layout.PositionOf(42, 3, 10, 2, 5);
        (float x2, float y2) = _layout.PositionOf(42, 3, 10, 2, 5);

        x1.ShouldBe(x2);
        y1.ShouldBe(y2);
    }

    [Fact]
    public void CircuitId_does_not_affect_position_only_rank_does()
    {
        (float x1, float y1) = _layout.PositionOf(1, 3, 10, 2, 5);
        (float x2, float y2) = _layout.PositionOf(999, 3, 10, 2, 5);

        x1.ShouldBe(x2);
        y1.ShouldBe(y2);
    }

    [Theory]
    [InlineData(1, 0, 1, 0, 1)]
    [InlineData(5, 0, 7, 0, 1)]
    [InlineData(5, 6, 7, 3, 4)]
    [InlineData(100, 99, 100, 24, 25)]
    public void Position_always_lands_inside_the_unit_square(uint circuitId, int circuitRank, int circuitCount, int deviceRank, int deviceCount)
    {
        (float x, float y) = _layout.PositionOf(circuitId, circuitRank, circuitCount, deviceRank, deviceCount);

        x.ShouldBeInRange(0f, 1f);
        y.ShouldBeInRange(0f, 1f);
    }

    [Fact]
    public void Distinct_devices_in_the_same_circuit_do_not_collide()
    {
        const int DeviceCount = 9;
        var points = new HashSet<(float X, float Y)>();

        for (int rank = 0; rank < DeviceCount; rank++)
        {
            points.Add(_layout.PositionOf(circuitId: 1, circuitRank: 0, circuitCount: 1, rank, DeviceCount));
        }

        points.Count.ShouldBe(DeviceCount);
    }

    [Fact]
    public void Distinct_circuits_do_not_collide()
    {
        const int CircuitCount = 9;
        var points = new HashSet<(float X, float Y)>();

        for (int rank = 0; rank < CircuitCount; rank++)
        {
            points.Add(_layout.PositionOf(circuitId: (uint)rank, rank, CircuitCount, deviceRankInCircuit: 0, deviceCountInCircuit: 1));
        }

        points.Count.ShouldBe(CircuitCount);
    }

    [Fact]
    public void Rejects_non_positive_circuit_count() =>
        Should.Throw<ArgumentOutOfRangeException>(() => _layout.PositionOf(1, 0, 0, 0, 1));

    [Fact]
    public void Rejects_non_positive_device_count() =>
        Should.Throw<ArgumentOutOfRangeException>(() => _layout.PositionOf(1, 0, 1, 0, 0));
}
