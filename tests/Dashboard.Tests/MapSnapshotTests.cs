using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class MapSnapshotTests
{
    [Fact]
    public void Homes_in_different_circuits_have_distinct_stable_points_regardless_of_eligibility()
    {
        HomeMapRowDto[] homes =
        [
            new(20, 2, null, false, false, false, true),
            new(10, 1, 4, true, true, true, false),
        ];
        SyntheticLayout layout = new();
        MapSnapshot first = MapBroadcastService.BuildSnapshot(new(42, homes), layout);
        MapSnapshot reversed = MapBroadcastService.BuildSnapshot(new(43, homes.Reverse().ToArray()), layout);
        first.Points.ShouldBe(reversed.Points);
        first.Points.Select(home => home.HomeId).ShouldBe([10u, 20u]);
        (first.Points[0].X, first.Points[0].Y).ShouldNotBe((first.Points[1].X, first.Points[1].Y));
        first.Points[0].UnderDispatch.ShouldBeTrue();
        first.Points[1].NetLoadKw.ShouldBeNull();
    }
}
