using Shouldly;
using Vpp.Market;
using Xunit;

namespace Vpp.Market.Tests;

/// <summary>
/// PJM's own hourly/5-minute shape has no real data yet (decision 0061), so these use a
/// synthetic shape - the engine itself is what 3.8 asks for, and it is shape-agnostic. The Mid-C
/// anchor values are real: $28.72/MWh and $38.72/MWh are
/// <c>data/midc.py build</c>'s own real output for 2024-12-26 and 2024-12-31 (decision 0067),
/// copied here rather than loaded from a file since there is nothing to parse - the anchor is
/// already a plain <c>decimal</c> by the time it reaches this engine.
/// </summary>
[Trait("Category", "Unit")]
public sealed class NorthwestAnchoredPricesTests
{
    private static readonly DateOnly Dec26 = new(2024, 12, 26);
    private static readonly DateOnly Dec31 = new(2024, 12, 31);

    private static PriceInterval Hour(DateOnly day, int hour, decimal price) => new(
        PriceProduct.DayAheadEnergy, new DateTimeOffset(day.Year, day.Month, day.Day, hour, 0, 0, TimeSpan.Zero),
        TimeSpan.FromHours(1), price);

    [Fact]
    public void Each_days_on_peak_average_equals_Mid_Cs_real_value_for_that_day()
    {
        PriceInterval[] shape =
        [
            Hour(Dec26, 6, 20m), Hour(Dec26, 10, 40m), Hour(Dec26, 14, 60m), // on-peak avg 40
            Hour(Dec26, 2, 5m), // off-peak, outside the window
        ];

        IReadOnlyList<PriceInterval> scaled = NorthwestAnchoredPrices.Scale(
            shape, new Dictionary<DateOnly, decimal> { [Dec26] = 28.72m },
            onPeakStartHourUtc: 6, onPeakEndHourUtc: 22);

        PriceInterval[] onPeak = [.. scaled.Where(interval => interval.IntervalStartUtc.Hour is 6 or 10 or 14)];
        onPeak.Average(interval => interval.Price).ShouldBe(28.72m);
    }

    [Fact]
    public void Off_peak_hours_scale_by_the_same_factor_as_on_peak_hours()
    {
        // On-peak average is 40 (20,40,60); Mid-C anchor 20 halves it - the off-peak 5 should
        // halve too, preserving the shape rather than flattening it to the anchor.
        PriceInterval[] shape = [Hour(Dec26, 6, 20m), Hour(Dec26, 10, 40m), Hour(Dec26, 14, 60m), Hour(Dec26, 2, 5m)];

        IReadOnlyList<PriceInterval> scaled = NorthwestAnchoredPrices.Scale(
            shape, new Dictionary<DateOnly, decimal> { [Dec26] = 20m }, 6, 22);

        scaled.Single(interval => interval.IntervalStartUtc.Hour == 2).Price.ShouldBe(2.5m);
    }

    [Fact]
    public void Multiple_days_each_scale_against_their_own_Mid_C_anchor()
    {
        PriceInterval[] shape =
        [
            Hour(Dec26, 10, 40m),
            Hour(Dec31, 10, 40m),
        ];

        IReadOnlyList<PriceInterval> scaled = NorthwestAnchoredPrices.Scale(
            shape,
            new Dictionary<DateOnly, decimal> { [Dec26] = 28.72m, [Dec31] = 38.72m },
            onPeakStartHourUtc: 6, onPeakEndHourUtc: 22);

        scaled.Single(interval => DateOnly.FromDateTime(interval.IntervalStartUtc.UtcDateTime) == Dec26)
            .Price.ShouldBe(28.72m);
        scaled.Single(interval => DateOnly.FromDateTime(interval.IntervalStartUtc.UtcDateTime) == Dec31)
            .Price.ShouldBe(38.72m);
    }

    [Fact]
    public void A_day_with_no_Mid_C_anchor_passes_through_unscaled()
    {
        PriceInterval[] shape = [Hour(Dec26, 10, 40m)];
        Dictionary<DateOnly, decimal> noAnchorForThisDay = [];

        IReadOnlyList<PriceInterval> scaled = NorthwestAnchoredPrices.Scale(shape, noAnchorForThisDay, 6, 22);

        scaled.Single().Price.ShouldBe(40m);
    }

    [Fact]
    public void A_day_with_nothing_in_the_on_peak_window_is_rejected()
    {
        PriceInterval[] shape = [Hour(Dec26, 2, 10m)]; // only an off-peak hour exists

        Should.Throw<ArgumentException>(() => NorthwestAnchoredPrices.Scale(
            shape, new Dictionary<DateOnly, decimal> { [Dec26] = 20m }, onPeakStartHourUtc: 6, onPeakEndHourUtc: 22));
    }

    [Theory]
    [InlineData(-1, 22)]
    [InlineData(6, 25)]
    [InlineData(10, 10)]
    [InlineData(15, 10)]
    public void An_invalid_on_peak_window_is_rejected(int start, int end)
    {
        PriceInterval[] shape = [Hour(Dec26, 10, 40m)];

        Should.Throw<ArgumentException>(() => NorthwestAnchoredPrices.Scale(
            shape, new Dictionary<DateOnly, decimal>(), start, end));
    }
}
