using Shouldly;
using Xunit;

namespace Sim.Weather.Tests;

public sealed class WeatherEventTests
{
    [Theory]
    [InlineData(-5, 4)]
    [InlineData(3, 4)]
    [InlineData(4, 5)]
    [InlineData(5, 9)]
    [InlineData(8, 9)]
    [InlineData(9, 10)]
    [InlineData(10, 11)]
    [Trait("Category", "Unit")]
    public void Weather_wakes_at_interpolation_and_coverage_boundaries(int now, int expected)
    {
        WeatherTrace weather = new(
            [new(-5, 10), new(8, 10), new(10, 12)],
            [new(-8, 100), new(3, 100), new(5, 200), new(11, 200)]);

        long next = weather.NextChangeAfter(now);
        next.ShouldBe(expected);
        for (long second = now + 1; second < next; second++)
        {
            weather.Sample(second).ShouldBe(weather.Sample(now));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Distinguishes_signed_zero_at_an_exact_observation()
    {
        WeatherTrace weather = new([new(0, -0f), new(8, -0f)], [new(0, 0f), new(8, 0f)]);
        weather.NextChangeAfter(0).ShouldBe(1);
    }
}
