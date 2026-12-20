using Shouldly;
using Vpp.Forecast;
using Xunit;

namespace Vpp.Forecast.Tests;

[Trait("Category", "Unit")]
public sealed class AvailabilityForecasterTests
{
    private static HistoricalAvailability Obs(int hour, bool weekend, float tempC, float kw) =>
        new(hour, weekend, tempC, kw);

    [Fact]
    public void Only_the_same_hour_and_day_type_within_tolerance_of_the_forecast_temperature_are_used()
    {
        HistoricalAvailability[] history =
        [
            Obs(17, weekend: false, tempC: 20f, kw: 100f), // matches
            Obs(18, weekend: false, tempC: 20f, kw: 999f), // wrong hour
            Obs(17, weekend: true, tempC: 20f, kw: 999f),  // wrong day type
            Obs(17, weekend: false, tempC: 40f, kw: 999f), // too far from forecast temperature
        ];

        AvailabilityForecastResult result = AvailabilityForecaster.Forecast(
            history, hourOfDay: 17, isWeekend: false, forecastTemperatureC: 20f,
            temperatureToleranceC: 5f, overrideRate: 0f, totalEligibleRatedKw: 1000f);

        result.P50Kw.ShouldBe(100f);
        result.P90Kw.ShouldBe(100f);
    }

    [Fact]
    public void A_temperature_just_inside_the_tolerance_is_included()
    {
        HistoricalAvailability[] history = [Obs(17, false, 24.9f, 50f)];

        AvailabilityForecastResult result = AvailabilityForecaster.Forecast(
            history, 17, false, forecastTemperatureC: 20f, temperatureToleranceC: 5f,
            overrideRate: 0f, totalEligibleRatedKw: 1000f);

        result.P50Kw.ShouldBe(50f);
    }

    [Fact]
    public void No_matching_history_is_rejected_rather_than_guessed()
    {
        HistoricalAvailability[] history = [Obs(17, false, 20f, 50f)];

        Should.Throw<InvalidOperationException>(() => AvailabilityForecaster.Forecast(
            history, hourOfDay: 3, isWeekend: false, forecastTemperatureC: 20f,
            temperatureToleranceC: 5f, overrideRate: 0f, totalEligibleRatedKw: 1000f));
    }

    [Fact]
    public void The_override_rate_scales_both_quantiles_down()
    {
        HistoricalAvailability[] history = [Obs(17, false, 20f, 100f)];

        AvailabilityForecastResult result = AvailabilityForecaster.Forecast(
            history, 17, false, 20f, 5f, overrideRate: 0.2f, totalEligibleRatedKw: 1000f);

        result.P50Kw.ShouldBe(80f);
        result.P90Kw.ShouldBe(80f);
    }

    [Fact]
    public void A_forecast_never_exceeds_the_total_eligible_rated_kW()
    {
        HistoricalAvailability[] history = [Obs(17, false, 20f, 500f)];

        AvailabilityForecastResult result = AvailabilityForecaster.Forecast(
            history, 17, false, 20f, 5f, overrideRate: 0f, totalEligibleRatedKw: 50f);

        result.P50Kw.ShouldBe(50f);
        result.P90Kw.ShouldBe(50f);
    }

    [Fact]
    public void Fewer_eligible_devices_never_increases_the_forecast()
    {
        HistoricalAvailability[] history = [Obs(17, false, 20f, 500f)];

        AvailabilityForecastResult withMoreDevices = AvailabilityForecaster.Forecast(
            history, 17, false, 20f, 5f, 0f, totalEligibleRatedKw: 1000f);
        AvailabilityForecastResult withFewerDevices = AvailabilityForecaster.Forecast(
            history, 17, false, 20f, 5f, 0f, totalEligibleRatedKw: 200f);

        withFewerDevices.P50Kw.ShouldBeLessThanOrEqualTo(withMoreDevices.P50Kw);
        withFewerDevices.P90Kw.ShouldBeLessThanOrEqualTo(withMoreDevices.P90Kw);
    }

    [Fact]
    public void Worse_weather_never_increases_the_forecast_given_monotonic_history()
    {
        // Availability falls the further the observation's own temperature is from a 20C
        // comfort point - constructed, not measured, but deliberately monotonic so this test
        // proves the algorithm does not invert that relationship, not that reality is monotonic.
        HistoricalAvailability[] history =
        [
            Obs(17, false, 20f, 100f),
            Obs(17, false, 25f, 90f),
            Obs(17, false, 30f, 80f),
            Obs(17, false, 35f, 70f),
        ];

        AvailabilityForecastResult mild = AvailabilityForecaster.Forecast(
            history, 17, false, forecastTemperatureC: 22f, temperatureToleranceC: 3f, 0f, 1000f);
        AvailabilityForecastResult extreme = AvailabilityForecaster.Forecast(
            history, 17, false, forecastTemperatureC: 34f, temperatureToleranceC: 3f, 0f, 1000f);

        extreme.P50Kw.ShouldBeLessThanOrEqualTo(mild.P50Kw);
        extreme.P90Kw.ShouldBeLessThanOrEqualTo(mild.P90Kw);
    }

    [Fact]
    public void P90_is_never_above_P50_for_the_same_sample()
    {
        HistoricalAvailability[] history =
            [.. Enumerable.Range(1, 20).Select(i => Obs(17, false, 20f, i))];

        AvailabilityForecastResult result = AvailabilityForecaster.Forecast(
            history, 17, false, 20f, 1f, 0f, 1000f);

        result.P90Kw.ShouldBeLessThanOrEqualTo(result.P50Kw);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(24)]
    public void An_out_of_range_hour_is_rejected(int hour)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => AvailabilityForecaster.Forecast(
            [Obs(0, false, 20f, 1f)], hour, false, 20f, 1f, 0f, 1000f));
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(1.1f)]
    public void An_out_of_range_override_rate_is_rejected(float rate)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => AvailabilityForecaster.Forecast(
            [Obs(0, false, 20f, 1f)], 0, false, 20f, 1f, rate, 1000f));
    }
}
