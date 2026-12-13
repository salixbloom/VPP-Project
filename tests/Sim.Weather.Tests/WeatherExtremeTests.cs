using Shouldly;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Weather.Tests;

public sealed class WeatherExtremeTests
{
    private const long Day = 86_400;

    [Theory]
    [InlineData(WeatherExtremeKind.HeatDome, 7, 9f, 600f)]
    [InlineData(WeatherExtremeKind.ArcticColdSnap, 4, -20f, 600f)]
    [InlineData(WeatherExtremeKind.WildfireSmokeWeek, 7, 0f, 210f)]
    [Trait("Category", "Unit")]
    public void Each_extreme_changes_only_its_window_and_ramps_at_both_edges(
        WeatherExtremeKind kind, int days, float temperatureDelta, float peakIrradiance)
    {
        long start = Day;
        WeatherSample baseSample = new(20f, 600f);
        WeatherTrace baseline = new([new(0, 20f), new(9 * Day, 20f)], [new(0, 600f), new(9 * Day, 600f)]);
        WeatherExtreme weather = new(baseline, kind, start);
        long end = start + (days * Day);

        weather.StartSeconds.ShouldBe(start);
        weather.EndSeconds.ShouldBe(end);
        weather.Sample(start - 1).ShouldBe(baseSample);
        weather.Sample(start).ShouldBe(baseSample);
        weather.Sample(end).ShouldBe(baseSample);
        weather.Sample(end + 1).ShouldBe(baseSample);
        weather.Sample(start + Day).OutdoorC.ShouldBe(20f + temperatureDelta);
        weather.Sample(start + Day).IrradianceWPerM2.ShouldBe(peakIrradiance, 0.001f);

        WeatherSample rising = weather.Sample(start + (Day / 2));
        WeatherSample falling = weather.Sample(end - (Day / 2));
        rising.ShouldBe(falling);
        rising.OutdoorC.ShouldBe(20f + (temperatureDelta / 2));
        rising.IrradianceWPerM2.ShouldBe((600f + peakIrradiance) / 2, 0.001f);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Smoke_keeps_night_dark_and_reduces_daylight()
    {
        WeatherTrace baseline = new([new(0, 20f), new(8 * Day, 20f)],
            [new(0, 0f), new(Day, 600f), new(2 * Day, 0f), new(8 * Day, 500f)]);
        WeatherExtreme smoke = new(baseline, WeatherExtremeKind.WildfireSmokeWeek, 0);
        smoke.Sample(Day).IrradianceWPerM2.ShouldBe(210f, 0.001f);
        smoke.Sample(2 * Day).IrradianceWPerM2.ShouldBe(0f);
    }

    [Fact]
    [Trait("Category", "Golden")]
    public void Heat_dome_matches_the_stored_week()
    {
        WeatherTrace baseline = new([new(-Day, 18f), new(8 * Day, 27f)],
            [new(-Day, 200f), new(8 * Day, 200f)]);
        WeatherExtreme heat = new(baseline, WeatherExtremeKind.HeatDome, startSeconds: 0);

        List<IReadOnlyList<double>> rows = [];
        for (long seconds = -Day / 2; seconds <= 15 * Day / 2; seconds += Day / 2)
        {
            WeatherSample sample = heat.Sample(seconds);
            rows.Add([seconds, sample.OutdoorC, sample.IrradianceWPerM2]);
        }

        GoldenFile.ShouldMatchGoldenTrace("heat-dome.csv", ["seconds", "outdoor_c", "irradiance_w_per_m2"],
            rows, relative: 0, absolute: 0);
    }
}
