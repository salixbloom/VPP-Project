using Shouldly;
using Vpp.Market;
using Xunit;

namespace Vpp.Market.Tests;

[Trait("Category", "Unit")]
public sealed class HistoricalReplayTests
{
    private static readonly DateTimeOffset Epoch = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static PriceInterval Hour(int hoursFromEpoch, decimal price) => new(
        PriceProduct.DayAheadEnergy, Epoch.AddHours(hoursFromEpoch), TimeSpan.FromHours(1), price);

    [Fact]
    public void Replay_returns_exactly_the_stored_prices_overlapping_the_window()
    {
        PriceInterval[] series = [Hour(0, 10m), Hour(1, 20m), Hour(2, 30m), Hour(3, 40m)];
        HistoricalReplay replay = new(series);

        IReadOnlyList<PriceInterval> result = replay.Prices(
            PriceProduct.DayAheadEnergy, Epoch.AddHours(1), Epoch.AddHours(3));

        result.ShouldBe([series[1], series[2]]);
    }

    [Fact]
    public void An_unknown_product_returns_empty_rather_than_throwing()
    {
        HistoricalReplay replay = new([Hour(0, 10m)]);

        replay.Prices(PriceProduct.Reserves, Epoch, Epoch.AddDays(1)).ShouldBeEmpty();
    }

    [Fact]
    public void A_window_with_no_overlap_returns_empty()
    {
        HistoricalReplay replay = new([Hour(0, 10m)]);

        replay.Prices(PriceProduct.DayAheadEnergy, Epoch.AddHours(5), Epoch.AddHours(10)).ShouldBeEmpty();
    }

    [Fact]
    public void Overlapping_intervals_for_the_same_product_are_rejected_at_construction()
    {
        PriceInterval first = new(PriceProduct.DayAheadEnergy, Epoch, TimeSpan.FromHours(2), 10m);
        PriceInterval overlapping = new(PriceProduct.DayAheadEnergy, Epoch.AddHours(1), TimeSpan.FromHours(1), 20m);

        Should.Throw<ArgumentException>(() => new HistoricalReplay([first, overlapping]));
    }

    [Fact]
    public void A_gap_between_intervals_is_tolerated_not_rejected()
    {
        // A real published series can legitimately miss an hour; that is not the same claim as
        // "the data is corrupt", which is what overlap rejection exists to catch.
        PriceInterval[] series = [Hour(0, 10m), Hour(5, 50m)];

        Should.NotThrow(() => new HistoricalReplay(series));
    }

    [Fact]
    public void Adjacent_back_to_back_intervals_are_not_treated_as_overlapping()
    {
        PriceInterval[] series = [Hour(0, 10m), Hour(1, 20m)];

        Should.NotThrow(() => new HistoricalReplay(series));
    }

    [Fact]
    public void Different_products_may_overlap_each_other_freely()
    {
        PriceInterval energy = new(PriceProduct.DayAheadEnergy, Epoch, TimeSpan.FromHours(1), 10m);
        PriceInterval capacity = new(PriceProduct.Capacity, Epoch, TimeSpan.FromDays(365), 100m);

        Should.NotThrow(() => new HistoricalReplay([energy, capacity]));
    }

    [Fact]
    public void ToUtc_before_fromUtc_is_rejected()
    {
        HistoricalReplay replay = new([Hour(0, 10m)]);

        Should.Throw<ArgumentOutOfRangeException>(
            () => replay.Prices(PriceProduct.DayAheadEnergy, Epoch.AddHours(2), Epoch));
    }
}
