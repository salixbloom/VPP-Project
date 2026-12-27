using Contracts.V1;
using Vpp.Bidding;
using Vpp.Forecast;
using Vpp.Market;
using Vpp.Rules;

namespace Vpp.ClosedLoop.Tests;

/// <summary>
/// PLAN-phase2.md 3.7's full loop, expressed as the inputs a pure orchestrator needs to chain
/// every Phase 3 engine: forecast (3.4) to bids (3.5) to clearing (3.2) to settlement (3.2/3.6)
/// to the ledger (3.6) - one call per device, one representative hour's forecast reused for both
/// capacity and reserves headroom (decision 0068's simplification: 3.4's own forecast is hourly,
/// 3.5's capacity bid is seasonal, and reconciling that granularity mismatch belongs to whichever
/// of those two sub-phases revisits it, not to this orchestrator).
/// </summary>
internal sealed record LoopInputs(
    RulesProfile Profile,
    uint DeviceId,
    bool CircuitConstrained,
    // 3.4: one representative availability forecast, reused for capacity and reserves headroom.
    IReadOnlyList<HistoricalAvailability> AvailabilityHistory,
    int HourOfDay,
    bool IsWeekend,
    float ForecastTemperatureC,
    float TemperatureToleranceC,
    float OverrideRate,
    float TotalEligibleRatedKw,
    // 3.5: capacity and reserves bid shape.
    float SafetyMarginFraction,
    long SeasonStartSeconds,
    uint SeasonDurationSeconds,
    long HourStartSeconds,
    float CapacityEventDurationHours,
    // 3.5: energy bid shape - discharge the pricier hours, within what energy bidding leaves for
    // capacity (see ClosedLoopOrchestrator's remarks on why energy runs first).
    IReadOnlyList<HourPrice> EnergyHours,
    float MaxDischargeKw,
    float MaxChargeKw,
    float AvailableEnergyKwh,
    float HeadroomKwh,
    // 3.2: the day-ahead/capacity/reserves clearing price series.
    IPriceEngine Prices,
    // 3.2/3.6: settlement and the ledger split.
    decimal RealTimePriceUsdPerMwh,
    decimal MeasuredEnergyKwh,
    decimal? MeasuredKwDuringCapacityStress,
    decimal PenaltyUsdPerKwShortfall,
    decimal CustomerSharePercent,
    bool NetMetered,
    // 3.3: SpokaneToday's own program - only used when Profile has no wholesale market access.
    float PeakEventLoadingFractionThreshold,
    IReadOnlyList<(long SimTimeSeconds, float LoadingFraction)> LoadingFractionSamples,
    decimal SpokaneTodayRateUsdPerKwh,
    decimal SpokaneTodayDeliveredKwh);
