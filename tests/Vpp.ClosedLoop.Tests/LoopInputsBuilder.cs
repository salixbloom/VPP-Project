using Vpp.Bidding;
using Vpp.ClosedLoop;
using Vpp.Forecast;
using Vpp.Market;
using Vpp.Rules;

namespace Vpp.ClosedLoop.Tests;

/// <summary>
/// A deterministic baseline <see cref="LoopInputs"/>, overridden per test via <c>with</c> -
/// <see cref="LoopInputs"/> has too many fields (one per chained engine) for every test to spell
/// out all of them, and a shared baseline keeps each test's own override visibly the point of
/// that test.
/// </summary>
internal static class LoopInputsBuilder
{
    internal const uint DeviceId = 1;
    internal const long HourStartSeconds = 43_200; // 12:00 UTC
    internal const long SeasonStartSeconds = 0;
    internal const uint SeasonDurationSeconds = 31_536_000; // 365 days

    internal static LoopInputs Baseline(IPriceEngine prices) => new(
        Profile: RulesProfile.RtoBaaja2108,
        DeviceId: DeviceId,
        CircuitConstrained: false,
        AvailabilityHistory:
        [
            new HistoricalAvailability(12, false, 20f, 80f),
            new HistoricalAvailability(12, false, 20f, 90f),
            new HistoricalAvailability(12, false, 20f, 100f),
            new HistoricalAvailability(12, false, 20f, 110f),
            new HistoricalAvailability(12, false, 20f, 120f),
        ],
        HourOfDay: 12,
        IsWeekend: false,
        ForecastTemperatureC: 20f,
        TemperatureToleranceC: 5f,
        OverrideRate: 0f,
        TotalEligibleRatedKw: 1000f,
        SafetyMarginFraction: 0f,
        SeasonStartSeconds: SeasonStartSeconds,
        SeasonDurationSeconds: SeasonDurationSeconds,
        HourStartSeconds: HourStartSeconds,
        CapacityEventDurationHours: 4f,
        EnergyHours:
        [
            new HourPrice(0, 10m),
            new HourPrice(3600, 50m),
            new HourPrice(7200, 30m),
            new HourPrice(10_800, 5m),
        ],
        MaxDischargeKw: 10f,
        MaxChargeKw: 10f,
        AvailableEnergyKwh: 20f, // budgets exactly 2 discharge hours
        HeadroomKwh: 10f, // budgets exactly 1 charge hour from what is left
        Prices: prices,
        RealTimePriceUsdPerMwh: 80m,
        MeasuredEnergyKwh: 20m,
        MeasuredKwDuringCapacityStress: null,
        PenaltyUsdPerKwShortfall: 15m,
        CustomerSharePercent: 70m,
        NetMetered: false,
        PeakEventLoadingFractionThreshold: 0.9f,
        LoadingFractionSamples: [(0, 0.5f), (60, 0.95f), (180, 0.85f)],
        SpokaneTodayRateUsdPerKwh: 0.35m,
        SpokaneTodayDeliveredKwh: 10m);

    /// <summary>
    /// A price engine covering exactly the baseline's own intervals: the four energy hours, the
    /// season-long capacity interval, and the one reserves hour - so every bid the baseline
    /// scenario produces has a real clearing price to award against.
    /// </summary>
    internal static HistoricalReplay BaselinePrices(decimal dayAheadPrice = 1m) => new(
    [
        new PriceInterval(PriceProduct.DayAheadEnergy, DateTimeOffset.FromUnixTimeSeconds(0), TimeSpan.FromHours(1), dayAheadPrice),
        new PriceInterval(PriceProduct.DayAheadEnergy, DateTimeOffset.FromUnixTimeSeconds(3600), TimeSpan.FromHours(1), dayAheadPrice),
        new PriceInterval(PriceProduct.DayAheadEnergy, DateTimeOffset.FromUnixTimeSeconds(7200), TimeSpan.FromHours(1), dayAheadPrice),
        new PriceInterval(PriceProduct.DayAheadEnergy, DateTimeOffset.FromUnixTimeSeconds(10_800), TimeSpan.FromHours(1), dayAheadPrice),
        new PriceInterval(PriceProduct.Capacity, DateTimeOffset.FromUnixTimeSeconds(SeasonStartSeconds),
            TimeSpan.FromSeconds(SeasonDurationSeconds), 300m),
        new PriceInterval(PriceProduct.Reserves, DateTimeOffset.FromUnixTimeSeconds(HourStartSeconds), TimeSpan.FromHours(1), 20m),
    ]);
}
