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

    [Fact]
    public void A_home_with_a_real_position_is_drawn_there()
    {
        HomeMapRowDto[] homes =
        [
            new(10, 1, 4, true, true, true, false, MapX: 0.25f, MapY: 0.75f),
            new(20, 2, 4, true, true, true, false),
        ];
        SyntheticLayout layout = new();
        IReadOnlyList<HomePoint> points = MapBroadcastService.BuildSnapshot(new(42, homes), layout).Points;
        (points[0].X, points[0].Y).ShouldBe((0.25f, 0.75f));
        (points[1].X, points[1].Y).ShouldBe(layout.PositionOf(2, 1, 2, 0, 1));
    }

    [Fact]
    public void Real_ground_is_drawn_only_when_every_home_has_a_real_position()
    {
        HomeMapRowDto placed = new(10, 1, 4, true, true, true, false, MapX: 0.25f, MapY: 0.75f);
        HomeMapRowDto invented = new(20, 2, 4, true, true, true, false);

        MapBroadcastService.BuildSnapshot(new(42, [placed]), new()).RealGround.ShouldBeTrue();
        MapBroadcastService.BuildSnapshot(new(42, [placed, invented]), new()).RealGround.ShouldBeFalse();
        MapBroadcastService.BuildSnapshot(new(42, []), new()).RealGround.ShouldBeFalse();
    }
}
