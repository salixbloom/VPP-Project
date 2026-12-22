using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class ReplayFrameTests
{
    [Fact]
    public void Compressed_projection_preserves_observations_and_ledger()
    {
        ReplayFrame frame = new(305, new(300, [new(1, 2, 0.1f, 0.2f, -4, false, true, true, true)]),
            [], [], [], new("RtoBaaja2108", 305, []), new("RtoBaaja2108", 300, 60, 300, 900, []),
            [new(1, "Capacity", 0, 300, 2m, 1m)], new(true, 300m, 0.01m, 80m, 1),
            new(4, 8, []), new(4, 4), new(0, 0, 0.1, 0.2), 3, 6);
        ReplayFrame restored = ReplayFrameStore.Decode(ReplayFrameStore.Encode(frame));
        restored.SimTimeSeconds.ShouldBe(frame.SimTimeSeconds);
        restored.Map.Points.ShouldBe(frame.Map.Points);
        restored.Ledger.ShouldBe(frame.Ledger);
        restored.Forecast.SimTimeSeconds.ShouldBe(frame.Forecast.SimTimeSeconds);
        restored.Settlement.ShouldBe(frame.Settlement);
        restored.ReadingsPerSecond.ShouldBe(6);
    }
}
