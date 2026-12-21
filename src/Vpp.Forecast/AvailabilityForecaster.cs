namespace Vpp.Forecast;

/// <summary>
/// PLAN-phase2.md 3.4: "for each pool and hour of the next day, a P50 and P90 estimate of
/// deliverable kW." "P90" here is an exceedance estimate, the convention this solution's own
/// wind/solar-adjacent forecasting language borrows from: the value actually delivered meets or
/// exceeds it about 90% of the time, which is why it is the conservative figure
/// (3.4: "commitments use P90") - the 10th percentile of the distribution, not the 90th.
/// </summary>
public static class AvailabilityForecaster
{
    /// <summary>
    /// Filters <paramref name="history"/> to the same <paramref name="hourOfDay"/> and
    /// <paramref name="isWeekend"/> day type, within <paramref name="temperatureToleranceC"/> of
    /// <paramref name="forecastTemperatureC"/> - "adjusted for forecast temperature" by selecting
    /// from what actually happened on similarly-cold-or-hot days, rather than by a fabricated
    /// temperature-sensitivity coefficient nothing in this solution has measured. Scales the
    /// resulting quantiles down by <paramref name="overrideRate"/> (3.4: "minus the observed
    /// override/opt-out rate"), then clamps both to <paramref name="totalEligibleRatedKw"/> - a
    /// forecast can never promise more than the pool's own eligible devices could physically
    /// deliver, which is also what makes a smaller eligible fleet (more devices offline) never
    /// produce a larger forecast.
    /// </summary>
    public static AvailabilityForecastResult Forecast(
        IReadOnlyList<HistoricalAvailability> history,
        int hourOfDay,
        bool isWeekend,
        float forecastTemperatureC,
        float temperatureToleranceC,
        float overrideRate,
        float totalEligibleRatedKw)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (hourOfDay is < 0 or > 23)
        {
            throw new ArgumentOutOfRangeException(nameof(hourOfDay), hourOfDay, "Must be 0-23.");
        }

        if (!float.IsFinite(temperatureToleranceC) || temperatureToleranceC <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(temperatureToleranceC), temperatureToleranceC, "Must be finite and positive.");
        }

        if (!float.IsFinite(overrideRate) || overrideRate is < 0f or > 1f)
        {
            throw new ArgumentOutOfRangeException(nameof(overrideRate), overrideRate, "Must be a fraction in [0, 1].");
        }

        if (!float.IsFinite(totalEligibleRatedKw) || totalEligibleRatedKw < 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalEligibleRatedKw), totalEligibleRatedKw, "Must be finite and nonnegative.");
        }

        float[] matching = [.. history
            .Where(observation => observation.HourOfDay == hourOfDay
                && observation.IsWeekend == isWeekend
                && Math.Abs(observation.TemperatureC - forecastTemperatureC) <= temperatureToleranceC)
            .Select(observation => observation.AvailableKw)
            .Order()];

        if (matching.Length == 0)
        {
            throw new InvalidOperationException(
                $"No history for hour {hourOfDay}, {(isWeekend ? "weekend" : "weekday")}, within " +
                $"{temperatureToleranceC}C of {forecastTemperatureC}C - nothing to forecast from.");
        }

        return Quantiles(matching, 1f - overrideRate, totalEligibleRatedKw);
    }

    /// <summary>Short-horizon empirical outlook from recent observed availability.
    /// Observations already incorporate eligibility and current communication confidence.</summary>
    public static AvailabilityForecastResult ForecastRecent(
        IReadOnlyList<float> observations, float totalEligibleRatedKw)
    {
        ArgumentNullException.ThrowIfNull(observations);
        if (observations.Count == 0 || observations.Any(value => !float.IsFinite(value) || value < 0))
        {
            throw new ArgumentException("Finite, nonnegative observations are required.", nameof(observations));
        }

        if (!float.IsFinite(totalEligibleRatedKw) || totalEligibleRatedKw < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(totalEligibleRatedKw));
        }

        return Quantiles([.. observations.Order()], 1, totalEligibleRatedKw);
    }

    private static AvailabilityForecastResult Quantiles(float[] matching, float scale, float totalEligibleRatedKw)
    {
        float p50 = Math.Clamp(ExceedanceQuantile(matching, 0.5) * scale, 0f, totalEligibleRatedKw);
        float p90 = Math.Clamp(ExceedanceQuantile(matching, 0.9) * scale, 0f, totalEligibleRatedKw);
        return new AvailabilityForecastResult(p50, p90);
    }

    /// <summary>
    /// The value <paramref name="sortedAscending"/> meets or exceeds <paramref name="exceedanceProbability"/>
    /// of the time: linear interpolation at rank (1 - p) x (n - 1), the standard nearest-rank
    /// percentile method. Monotonically nonincreasing in <paramref name="exceedanceProbability"/>
    /// by construction, so P90 (0.9) is never above P50 (0.5) for the same sample set.
    /// </summary>
    private static float ExceedanceQuantile(float[] sortedAscending, double exceedanceProbability)
    {
        double rank = (1 - exceedanceProbability) * (sortedAscending.Length - 1);
        int lower = (int)Math.Floor(rank);
        int upper = (int)Math.Ceiling(rank);
        if (lower == upper)
        {
            return sortedAscending[lower];
        }

        double fraction = rank - lower;
        return (float)(sortedAscending[lower] + ((sortedAscending[upper] - sortedAscending[lower]) * fraction));
    }
}
