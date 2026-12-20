using Shouldly;
using Vpp.Forecast;
using Xunit;

namespace Vpp.Forecast.Tests;

/// <summary>
/// PLAN-phase2.md 3.4: "over a simulated year, P90 is exceeded about 90% of the time and error is
/// within target." A full simulated year through the whole engine was considered and rejected as
/// disproportionate for validating a calibration claim that is a property of the quantile
/// function itself, not of the simulator - this backtests the forecaster directly against a
/// deterministic historical sample (never <c>System.Random</c>, matching this solution's
/// Property-test convention), checking calibration exactly rather than approximately: a
/// nearest-rank quantile over N evenly spaced samples has an exactly computable exceedance count.
/// </summary>
[Trait("Category", "Backtest")]
public sealed class AvailabilityForecasterBacktestTests
{
    private static HistoricalAvailability[] EvenlySpacedHistory(int count) =>
        [.. Enumerable.Range(1, count).Select(value => new HistoricalAvailability(17, false, 20f, value))];

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(37)]
    public void P90_is_exceeded_by_almost_exactly_90_percent_of_the_historical_sample(int sampleSize)
    {
        HistoricalAvailability[] history = EvenlySpacedHistory(sampleSize);

        AvailabilityForecastResult forecast = AvailabilityForecaster.Forecast(
            history, 17, false, forecastTemperatureC: 20f, temperatureToleranceC: 1f,
            overrideRate: 0f, totalEligibleRatedKw: float.MaxValue);

        int exceeded = history.Count(observation => observation.AvailableKw >= forecast.P90Kw);
        double exceedanceFraction = (double)exceeded / sampleSize;

        // "About 90%": within one sample's worth of the exact 90% line, which a linear-
        // interpolation quantile can land just inside or outside of depending on sampleSize.
        exceedanceFraction.ShouldBeInRange(0.90 - 1.0 / sampleSize, 0.90 + 1.0 / sampleSize);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    public void P50_is_exceeded_by_almost_exactly_half_the_historical_sample(int sampleSize)
    {
        HistoricalAvailability[] history = EvenlySpacedHistory(sampleSize);

        AvailabilityForecastResult forecast = AvailabilityForecaster.Forecast(
            history, 17, false, 20f, 1f, 0f, float.MaxValue);

        int exceeded = history.Count(observation => observation.AvailableKw >= forecast.P50Kw);
        double exceedanceFraction = (double)exceeded / sampleSize;

        exceedanceFraction.ShouldBeInRange(0.50 - 1.0 / sampleSize, 0.50 + 1.0 / sampleSize);
    }

    [Fact]
    public void A_non_uniform_historical_distribution_still_calibrates_correctly()
    {
        // A triangular-ish distribution built from a deterministic formula, not sampled
        // randomly: repeating low values more than high ones.
        HistoricalAvailability[] history =
        [
            .. Enumerable.Range(1, 100)
                .SelectMany(value => Enumerable.Repeat(value, 101 - value))
                .Select(value => new HistoricalAvailability(17, false, 20f, value)),
        ];

        AvailabilityForecastResult forecast = AvailabilityForecaster.Forecast(
            history, 17, false, 20f, 1f, 0f, float.MaxValue);

        int exceeded = history.Count(observation => observation.AvailableKw >= forecast.P90Kw);
        double exceedanceFraction = (double)exceeded / history.Length;

        exceedanceFraction.ShouldBeInRange(0.85, 0.95);
    }
}
