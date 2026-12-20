namespace Vpp.Forecast;

/// <summary>
/// One recorded observation of a pool's deliverable kW, for PLAN-phase2.md 3.4's baseline:
/// "recent history for the same hour and day type."
/// </summary>
public sealed record HistoricalAvailability(int HourOfDay, bool IsWeekend, float TemperatureC, float AvailableKw);

/// <summary>P50 and P90 deliverable-kW estimates for one pool, one hour.</summary>
public sealed record AvailabilityForecastResult(float P50Kw, float P90Kw);
