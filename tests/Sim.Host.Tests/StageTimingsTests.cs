using ServiceDefaults;
using Shouldly;
using Xunit;

namespace Sim.Host.Tests;

/// <summary>Stage timers (decision 0087).</summary>
public sealed class StageTimingsTests
{
    [Fact]
    [Trait("Category", "Property")]
    public void Every_duration_lands_in_a_bin_at_most_an_eighth_too_high()
    {
        int previous = -1;
        for (long ticks = 0; ticks < 1L << 40; ticks += Math.Max(1, ticks / 50))
        {
            int bin = StageReading.BinOf(ticks);
            bin.ShouldBeInRange(Math.Max(previous, 0), StageReading.BinCount - 1);
            StageReading.UpperTicks(bin).ShouldBeInRange(ticks, ticks + (ticks / 8));
            previous = bin;
        }

        StageReading.BinOf(long.MaxValue).ShouldBeLessThan(StageReading.BinCount);
    }

    [Fact]
    [Trait("Category", "Analytical")]
    public void Totals_averages_and_percentiles_match_known_durations()
    {
        Stage stage = new();
        for (int ms = 1; ms <= 100; ms++)
        {
            stage.Record(TimeSpan.FromMilliseconds(ms));
        }

        StageReading reading = stage.Read();
        reading.Count.ShouldBe(100);
        reading.TotalSeconds.ShouldBe(5.05, 1e-9);
        reading.MeanMs.ShouldBe(50.5, 1e-9);
        reading.PercentileMs(0.5).ShouldBeInRange(50, 56.25);
        reading.PercentileMs(0.95).ShouldBeInRange(95, 106.9);
        reading.LongestTicks.ShouldBe(TimeSpan.FromMilliseconds(100).Ticks);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_period_counts_only_what_happened_in_it()
    {
        Stage stage = new();
        stage.Record(TimeSpan.FromSeconds(10));
        StageReading before = stage.Read();
        stage.Record(TimeSpan.FromMilliseconds(2));
        stage.Record(TimeSpan.FromMilliseconds(4));

        StageReading period = stage.Read().Since(before);
        period.Count.ShouldBe(2);
        period.MeanMs.ShouldBe(3, 1e-9);
        period.PercentileMs(0.99).ShouldBeLessThan(5);
        stage.Read().Since(null).Count.ShouldBe(3);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Overlapping_measurements_lose_nothing()
    {
        Stage stage = new();
        Parallel.For(0, 10_000, _ => stage.Record(TimeSpan.FromTicks(3)));
        stage.Read().Count.ShouldBe(10_000);
        stage.Read().Ticks.ShouldBe(30_000);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_name_always_means_the_same_stage_and_appears_in_the_snapshot()
    {
        using (StageTimings.Stage("test/once").Measure())
        {
        }

        StageTimings.Stage("test/once").ShouldBeSameAs(StageTimings.Stage("test/once"));
        StageTimings.Snapshot().Stages["test/once"].Count.ShouldBe(1);
    }
}
