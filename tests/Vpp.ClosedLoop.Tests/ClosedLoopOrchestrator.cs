using Contracts.V1;
using Vpp.Bidding;
using Vpp.Forecast;
using Vpp.Market;
using Vpp.Settlement;

namespace Vpp.ClosedLoop.Tests;

/// <summary>
/// PLAN-phase2.md 3.7: "sim to VPP (forecast to bids) to market to awards to dispatch to sim to
/// meter data to settlement." This is the forecast-to-ledger half, expressed as one pure,
/// synchronous function chaining 3.1-3.6's engines - "dispatch to sim" (actually delivering an
/// award) is already built (2.6-2.8's <c>DispatchPublisherService</c>/<c>ClosedLoopDriver</c>)
/// and is a live-host concern this orchestrator does not reach into, the same deferred-wiring
/// boundary every other Phase 3 engine has drawn. Returns <see cref="LedgerEntry"/> records
/// rather than writing them anywhere - persisting them through an <see cref="ISettlementLedger"/>
/// is the caller's job, which is why this type depends on none of Market.Sim's infrastructure.
/// </summary>
internal static class ClosedLoopOrchestrator
{
    public static LoopOutcome Run(LoopInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        return inputs.Profile.WholesaleMarketAccess ? RunWholesale(inputs) : RunSpokaneToday(inputs);
    }

    /// <summary>
    /// <c>SpokaneToday</c> (decision 0056) has no wholesale market access at all, so none of
    /// 3.1-3.6's market machinery runs for it - only its own program (decision 0063): a
    /// load-threshold peak event, paid at a flat rate. Confirms "runs under both profiles"
    /// (3.7's own test) by actually exercising a materially different pipeline, not by returning
    /// early.
    /// </summary>
    private static LoopOutcome RunSpokaneToday(LoopInputs inputs)
    {
        PeakEventDetector detector = new(inputs.PeakEventLoadingFractionThreshold);
        foreach ((long simTimeSeconds, float loadingFraction) in inputs.LoadingFractionSamples)
        {
            detector.Observe(simTimeSeconds, loadingFraction);
        }

        List<UtilityEventPayment> payments =
        [
            .. detector.Events.Select(peakEvent =>
                SpokaneTodayProgram.Pay(peakEvent, inputs.SpokaneTodayDeliveredKwh, inputs.SpokaneTodayRateUsdPerKwh)),
        ];

        return new LoopOutcome([], [], [], [], [], payments);
    }

    private static LoopOutcome RunWholesale(LoopInputs inputs)
    {
        // 3.4: one forecast, reused for both capacity's and reserves' headroom (see LoopInputs's
        // remarks on the granularity mismatch this orchestrator does not attempt to resolve).
        AvailabilityForecastResult forecast = AvailabilityForecaster.Forecast(
            inputs.AvailabilityHistory, inputs.HourOfDay, inputs.IsWeekend, inputs.ForecastTemperatureC,
            inputs.TemperatureToleranceC, inputs.OverrideRate, inputs.TotalEligibleRatedKw);

        // 3.5 energy, bid first: discharging the priciest hours consumes part of today's energy
        // budget before capacity ever sees it. This is deliberate, not an arbitrary ordering - it
        // is what makes a Mid-C stress day (3.8), where more hours clear profitably for energy,
        // naturally leave less energy behind for capacity to stand behind, which is exactly
        // "commits less capacity... on stress days" (3.8's own metamorphic test).
        EnergyBidPlan energyPlan = EnergyBidder.Plan(
            firstBidId: 1, inputs.EnergyHours, inputs.MaxDischargeKw, inputs.MaxChargeKw,
            inputs.AvailableEnergyKwh, inputs.HeadroomKwh, inputs.CircuitConstrained);

        float energyCommittedKwh = energyPlan.DischargeBids.Count * inputs.MaxDischargeKw;
        float remainingEnergyKwh = Math.Max(0f, inputs.AvailableEnergyKwh - energyCommittedKwh);

        // Capacity's own P90 is capped by what remaining energy can sustain for one capacity
        // event's duration - a battery that spent its energy on arbitrage today has objectively
        // less left to stand behind a same-day capacity call.
        float sustainableFromRemainingEnergyKw = inputs.CapacityEventDurationHours > 0f
            ? remainingEnergyKwh / inputs.CapacityEventDurationHours
            : 0f;
        float effectiveCapacityP90Kw = Math.Min(forecast.P90Kw, sustainableFromRemainingEnergyKw);

        ulong nextBidId = (ulong)energyPlan.DischargeBids.Count + 1;
        Bid? capacityBid = CapacityBidder.Bid(
            nextBidId++, inputs.SeasonStartSeconds, inputs.SeasonDurationSeconds,
            effectiveCapacityP90Kw, inputs.SafetyMarginFraction, inputs.CircuitConstrained);

        Bid? reservesBid = ReservesBidder.Bid(
            nextBidId, inputs.HourStartSeconds, forecast.P90Kw, capacityBid?.QuantityKw ?? 0f,
            inputs.SafetyMarginFraction, inputs.CircuitConstrained);

        List<Bid> bids = [.. energyPlan.DischargeBids];
        if (capacityBid is not null)
        {
            bids.Add(capacityBid);
        }

        if (reservesBid is not null)
        {
            bids.Add(reservesBid);
        }

        IReadOnlyList<Award> awards = MarketClearing.Clear(bids, inputs.Prices);

        List<SettlementStatement> statements = [];
        List<LedgerEntry> ledgerEntries = [];
        foreach (Award award in awards)
        {
            SettlementStatement statement = award.Product switch
            {
                MarketProduct.DayAheadEnergy => Settlements.SettleEnergy(
                    award, inputs.RealTimePriceUsdPerMwh, inputs.MeasuredEnergyKwh),
                MarketProduct.Capacity => Settlements.SettleCapacity(
                    award, inputs.MeasuredKwDuringCapacityStress, inputs.PenaltyUsdPerKwShortfall),
                MarketProduct.Reserves => Settlements.SettleReserves(award),
                _ => throw new InvalidOperationException($"Unexpected awarded product {award.Product}."),
            };
            statements.Add(statement);

            if (!NetMeteringRule.IsPayable(inputs.NetMetered, award.Product))
            {
                continue;
            }

            (decimal customerShare, decimal vppShare) =
                RevenueSplit.Split(statement.NetUsd, inputs.CustomerSharePercent);
            ledgerEntries.Add(new LedgerEntry(
                inputs.DeviceId, award.Product.ToString(), statement.IntervalStartSeconds,
                statement.IntervalDurationSeconds, customerShare, vppShare));
        }

        return new LoopOutcome(bids, awards, statements, ledgerEntries, energyPlan.ChargeHours, []);
    }
}
