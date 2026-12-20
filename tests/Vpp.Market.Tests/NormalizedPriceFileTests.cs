using Shouldly;
using Vpp.Market;
using Xunit;

namespace Vpp.Market.Tests;

/// <summary>
/// <c>pjm-capacity-rto.csv</c> is the real output of <c>data/pjm.py build</c> against PJM's
/// genuinely public RPM auction summary (decision 0061) - copied here so the Docker-free test
/// suite can parse real data without running the Python/Docker pipeline. 22 consecutive delivery
/// years, DY 07/08 through DY 28/29, confirmed gapless and non-overlapping by construction (each
/// delivery year runs June 1 to the next June 1) and by <see cref="A_delivery_year_gap_or_overlap_in_the_real_series_would_fail_HistoricalReplay"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class NormalizedPriceFileTests
{
    private static string GoldenPath => Path.Combine(
        AppContext.BaseDirectory, "GoldenFiles", "pjm-capacity-rto.csv");

    [Fact]
    public void The_real_capacity_file_loads_all_22_delivery_years()
    {
        IReadOnlyList<PriceInterval> intervals = NormalizedPriceFile.Load(GoldenPath, PriceProduct.Capacity);

        intervals.Count.ShouldBe(22);
        intervals.ShouldAllBe(interval => interval.Product == PriceProduct.Capacity);
        intervals[0].IntervalStartUtc.ShouldBe(new DateTimeOffset(2007, 6, 1, 0, 0, 0, TimeSpan.Zero));
        intervals[0].Price.ShouldBe(40.80m);
        intervals[^1].IntervalStartUtc.ShouldBe(new DateTimeOffset(2028, 6, 1, 0, 0, 0, TimeSpan.Zero));
        intervals[^1].Price.ShouldBe(325.00m);

        // DY 26/27 - the record-high Base Residual Auction result.
        intervals.Single(interval => interval.IntervalStartUtc.Year == 2026).Price.ShouldBe(329.17m);
    }

    [Fact]
    public void A_delivery_year_gap_or_overlap_in_the_real_series_would_fail_HistoricalReplay()
    {
        // Constructing HistoricalReplay validates no-overlap; this also proves the real file is
        // internally consistent (PLAN-phase2.md 3.1: "normalized series have no gaps or overlaps").
        IReadOnlyList<PriceInterval> intervals = NormalizedPriceFile.Load(GoldenPath, PriceProduct.Capacity);
        HistoricalReplay replay = new(intervals);

        IReadOnlyList<PriceInterval> all = replay.Prices(
            PriceProduct.Capacity, DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        all.Count.ShouldBe(22);
        for (int index = 1; index < all.Count; index++)
        {
            all[index].IntervalStartUtc.ShouldBe(all[index - 1].IntervalEndUtc,
                "the real series is contiguous: each delivery year starts exactly when the prior one ends");
        }
    }

    [Fact]
    public void Loading_the_wrong_expected_product_is_rejected()
    {
        Should.Throw<FormatException>(() => NormalizedPriceFile.Load(GoldenPath, PriceProduct.DayAheadEnergy));
    }

    [Fact]
    public void A_bad_header_is_rejected()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "not,the,right,header\n");
            Should.Throw<FormatException>(() => NormalizedPriceFile.Load(path, PriceProduct.Capacity));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_malformed_row_is_rejected_rather_than_silently_skipped()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                product,interval_start_utc,interval_length_seconds,price_usd
                Capacity,not-a-timestamp,31536000,100.00
                """);

            Should.Throw<FormatException>(() => NormalizedPriceFile.Load(path, PriceProduct.Capacity));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
