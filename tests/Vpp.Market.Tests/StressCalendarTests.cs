using Shouldly;
using Vpp.Market;
using Xunit;

namespace Vpp.Market.Tests;

[Trait("Category", "Unit")]
public sealed class StressCalendarTests
{
    private static PriceInterval Hour(DateTimeOffset start, decimal price) => new(
        PriceProduct.DayAheadEnergy, start, TimeSpan.FromHours(1), price);

    [Fact]
    public void Flags_exactly_the_top_N_highest_priced_hours_within_a_season()
    {
        DateTimeOffset summerDay = new(2024, 7, 10, 0, 0, 0, TimeSpan.Zero);
        PriceInterval[] series =
        [
            Hour(summerDay, 10m),
            Hour(summerDay.AddHours(1), 999m),   // highest
            Hour(summerDay.AddHours(2), 30m),
            Hour(summerDay.AddHours(3), 500m),   // second highest
            Hour(summerDay.AddHours(4), 20m),
        ];

        IReadOnlySet<PriceInterval> flagged = StressCalendar.Flag(series, topNPerSeason: 2);

        flagged.ShouldBe([series[1], series[3]], ignoreOrder: true);
    }

    [Fact]
    public void Seasons_are_grouped_by_calendar_quarter_and_never_merged_across_them()
    {
        DateTimeOffset winterHour = new(2024, 1, 15, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset summerHour = new(2024, 7, 15, 0, 0, 0, TimeSpan.Zero);
        PriceInterval winter = Hour(winterHour, 1000m);
        PriceInterval summer = Hour(summerHour, 1m);

        // Even though winter's price dwarfs summer's, each season gets its own top-N - summer's
        // single hour is still flagged within its own season.
        IReadOnlySet<PriceInterval> flagged = StressCalendar.Flag([winter, summer], topNPerSeason: 1);

        flagged.ShouldBe([winter, summer], ignoreOrder: true);
    }

    [Fact]
    public void December_is_grouped_with_the_following_Januarys_winter_not_its_own_calendar_year()
    {
        PriceInterval december = Hour(new DateTimeOffset(2023, 12, 20, 0, 0, 0, TimeSpan.Zero), 5m);
        PriceInterval january = Hour(new DateTimeOffset(2024, 1, 20, 0, 0, 0, TimeSpan.Zero), 1000m);

        // One winter, one flag: if December fell in its own group, both would be flagged.
        IReadOnlySet<PriceInterval> flagged = StressCalendar.Flag([december, january], topNPerSeason: 1);

        flagged.ShouldBe([january]);
    }

    [Fact]
    public void Ties_at_the_cutoff_break_by_earliest_start_time_deterministically()
    {
        DateTimeOffset day = new(2024, 7, 1, 0, 0, 0, TimeSpan.Zero);
        PriceInterval earlier = Hour(day, 100m);
        PriceInterval later = Hour(day.AddHours(1), 100m);

        IReadOnlySet<PriceInterval> flagged = StressCalendar.Flag([later, earlier], topNPerSeason: 1);

        flagged.ShouldBe([earlier]);
    }

    [Fact]
    public void A_non_positive_topN_is_rejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => StressCalendar.Flag([Hour(DateTimeOffset.UtcNow, 1m)], 0));
    }
}
