using Contracts.V1;
using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Settlement.Tests;

[Trait("Category", "Unit")]
public sealed class DeliveryMeasurementTests
{
    private static MeterInterval Interval(long startSeconds, double importKwh, double exportKwh = 0, uint homeId = 1) => new()
    {
        HomeId = homeId,
        IntervalStartSeconds = startSeconds,
        IntervalDurationSeconds = 3600,
        ImportKwh = importKwh,
        ExportKwh = exportKwh,
    };

    [Fact]
    public void A_home_that_drew_less_than_its_baseline_delivered_the_difference()
    {
        MeterInterval[] baseline = [Interval(0, importKwh: 10), Interval(3600, importKwh: 10)];
        MeterInterval eventInterval = Interval(7200, importKwh: 4);

        decimal delivered = DeliveryMeasurement.MeasuredDeliveryKwh(baseline, eventInterval);

        delivered.ShouldBe(6m);
    }

    [Fact]
    public void A_home_that_drew_more_than_its_baseline_delivered_a_negative_amount()
    {
        MeterInterval[] baseline = [Interval(0, importKwh: 5)];
        MeterInterval eventInterval = Interval(3600, importKwh: 8);

        decimal delivered = DeliveryMeasurement.MeasuredDeliveryKwh(baseline, eventInterval);

        delivered.ShouldBe(-3m);
    }

    [Fact]
    public void Exporting_more_than_baseline_counts_as_delivery_too()
    {
        MeterInterval[] baseline = [Interval(0, importKwh: 0, exportKwh: 0)];
        MeterInterval eventInterval = Interval(3600, importKwh: 0, exportKwh: 5);

        decimal delivered = DeliveryMeasurement.MeasuredDeliveryKwh(baseline, eventInterval);

        delivered.ShouldBe(5m);
    }

    [Fact]
    public void No_baseline_intervals_is_rejected_rather_than_dividing_by_zero()
    {
        Should.Throw<ArgumentException>(
            () => DeliveryMeasurement.MeasuredDeliveryKwh([], Interval(0, 1)));
    }

    [Fact]
    public void SelectBaseline_keeps_only_the_same_home_same_hour_preceding_days()
    {
        DateTimeOffset noon = new(2024, 7, 10, 12, 0, 0, TimeSpan.Zero);
        MeterInterval eventInterval = Interval(noon.ToUnixTimeSeconds(), 5, homeId: 1);

        MeterInterval sameHomeSameHourYesterday = Interval(noon.AddDays(-1).ToUnixTimeSeconds(), 8, homeId: 1);
        MeterInterval sameHomeDifferentHour = Interval(noon.AddDays(-1).AddHours(1).ToUnixTimeSeconds(), 99, homeId: 1);
        MeterInterval differentHome = Interval(noon.AddDays(-1).ToUnixTimeSeconds(), 99, homeId: 2);
        MeterInterval tooFarBack = Interval(noon.AddDays(-30).ToUnixTimeSeconds(), 99, homeId: 1);
        MeterInterval theEventItself = eventInterval;

        IReadOnlyList<MeterInterval> baseline = DeliveryMeasurement.SelectBaseline(
            [sameHomeSameHourYesterday, sameHomeDifferentHour, differentHome, tooFarBack, theEventItself],
            eventInterval, lookbackDays: 10);

        baseline.ShouldBe([sameHomeSameHourYesterday]);
    }

    [Fact]
    public void A_non_positive_lookback_is_rejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => DeliveryMeasurement.SelectBaseline([], Interval(0, 1), lookbackDays: 0));
    }
}
