using CsCheck;
using Shouldly;
using Xunit;

namespace Sim.Grid.Tests;

public sealed class GridMonitorTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Loads_and_overload_durations_are_independent_at_every_grid_level()
    {
        GridRatings ratings = new([50f, 100f], [100f, 200f], [250f]);
        GridMonitor grid = new(ratings);

        grid.Observe(30, 30, [25d, -150d], [40d, -240d], [-200d]);
        grid.Transformers[0].LoadingPercent.ShouldBe(50d);
        grid.Transformers[0].OverloadMinutes.ShouldBe(0d);
        grid.Transformers[1].LoadingPercent.ShouldBe(150d);
        grid.Transformers[1].OverloadMinutes.ShouldBe(0.5d);
        grid.Circuits[0].LoadingPercent.ShouldBe(40d, 0.0001);
        grid.Circuits[1].LoadingPercent.ShouldBe(120d, 0.0001);
        grid.Circuits[1].OverloadMinutes.ShouldBe(0.5d);
        grid.Substations[0].LoadingPercent.ShouldBe(80d, 0.0001);
        grid.Substations[0].OverloadMinutes.ShouldBe(0d);
        grid.Transitions.ToArray().ShouldBe([new GridTransition(2, 30, new GridLoading(1.2f, 30, true))]);

        grid.Observe(45, 15, [25d, -125d], [40d, -205d], [-270d]);
        grid.Transitions.Length.ShouldBe(0, "a sustained overload emits no new edge");
        grid.Transformers[1].OverloadSeconds.ShouldBe(45);
        grid.Circuits[1].OverloadSeconds.ShouldBe(45);
        grid.Substations[0].OverloadSeconds.ShouldBe(15);

        grid.Observe(65, 20, [50d, -100d], [100d, -200d], [250d]);
        grid.Transformers[0].Overloaded.ShouldBeFalse();
        grid.Circuits[0].Overloaded.ShouldBeFalse();
        grid.Substations[0].Overloaded.ShouldBeFalse();
        grid.Substations[0].OverloadMinutes.ShouldBe(0.25d);
        grid.Transitions.ToArray().ShouldBe([new GridTransition(2, 65, new GridLoading(1f, 45, false))]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Simultaneous_circuit_edges_are_emitted_in_one_based_city_order()
    {
        GridMonitor grid = new(new GridRatings([], [100f, 100f, 100f], []));
        grid.Observe(1, 1, [], [110d, 0d, -105d], []);
        grid.Transitions.ToArray().ShouldBe(
            [new GridTransition(1, 1, new GridLoading(1.1f, 1, true)),
             new GridTransition(3, 1, new GridLoading(1.05f, 1, true))]);
        grid.Observe(4, 3, [], [-101d, 115d, -100d], []);
        grid.Transitions.ToArray().ShouldBe(
            [new GridTransition(2, 4, new GridLoading(1.15f, 3, true)),
             new GridTransition(3, 4, new GridLoading(1f, 1, false))]);
        grid.Circuits[0].OverloadSeconds.ShouldBe(4);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Invalid_observations_do_not_erase_changes_or_advance_the_grid()
    {
        GridMonitor grid = new(new GridRatings([50f], [100f], [100f]));
        grid.Observe(5, 5, [150d], [150d], [150d]);
        GridTransition entered = grid.Transitions[0];

        Should.Throw<ArgumentException>(() => grid.Observe(7, 1, [150d], [150d], [150d]));
        Should.Throw<ArgumentOutOfRangeException>(() => grid.Observe(5, 0, [150d], [150d], [150d]));
        Should.Throw<ArgumentException>(() => grid.Observe(6, 1, [150d], [150d], [double.NaN]));
        Should.Throw<ArgumentException>(() => grid.Observe(6, 1, [150d], [150d], [double.MaxValue]));
        Should.Throw<ArgumentException>(() => grid.Observe(6, 1, [], [150d], [150d]));

        grid.Transitions[0].ShouldBe(entered);
        grid.Transformers[0].OverloadSeconds.ShouldBe(5);
        grid.Observe(6, 1, [150d], [150d], [150d]);
        grid.Transitions.Length.ShouldBe(0);
        grid.Substations[0].OverloadSeconds.ShouldBe(6);
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Only_seconds_strictly_over_the_rating_accumulate()
    {
        Gen.Select(Gen.Int[-150, 150], Gen.Int[1, 90]).Array[40].Sample(intervals =>
        {
            GridMonitor grid = new(new GridRatings([], [100f], []));
            long elapsed = 0;
            long expected = 0;
            bool previous = false;
            foreach ((int kw, int seconds) in intervals)
            {
                elapsed += seconds;
                bool overloaded = kw is < -100 or > 100;
                expected += overloaded ? seconds : 0;

                grid.Observe(elapsed, seconds, [], [kw], []);
                grid.Circuits[0].OverloadSeconds.ShouldBe(expected);
                grid.Circuits[0].OverloadMinutes.ShouldBe(expected / 60d);
                grid.Circuits[0].Overloaded.ShouldBe(overloaded);
                grid.Transitions.Length.ShouldBe(previous == overloaded ? 0 : 1);
                previous = overloaded;
            }
        }, iter: 600, seed: new PCG(3u, 0xFEEDEUL).ToString());
    }
}
