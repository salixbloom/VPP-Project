using Contracts.V1;

namespace Vpp.Bidding;

/// <summary>One hour of the next day's forecast day-ahead energy price.</summary>
public sealed record HourPrice(long HourStartSeconds, decimal PriceUsdPerMwh);

/// <summary>
/// One hour the device charges (buys at the retail rate) rather than bids into the market - see
/// <see cref="EnergyBidder"/>'s remarks for why charging is not a <see cref="Bid"/>.
/// </summary>
public sealed record ChargeHour(long HourStartSeconds, float ChargeKw);

/// <summary>One device's energy plan for the next day: which hours to sell into, which to charge in.</summary>
public sealed record EnergyBidPlan(IReadOnlyList<Bid> DischargeBids, IReadOnlyList<ChargeHour> ChargeHours);

/// <summary>
/// PLAN-phase2.md 3.5: "charge batteries in the cheapest forecast hours, discharge in the most
/// expensive, within state-of-charge... limits."
/// <para>
/// Only discharge becomes a <see cref="Bid"/>. Decision 0062's <c>MarketClearing.Clear</c> (3.2)
/// only ever awards a <em>supply</em> bid - "accepted if bid price &lt;= clearing price" - because
/// that is the only side PLAN's own day-ahead energy description names ("hourly bids... accepted
/// if bid price &lt;= clearing price"). There is no wholesale buy-side mechanism in this solution
/// to bid a purchase into, so charging is scheduled as an internal operational decision against
/// whatever retail rate applies, not a market bid - stated here rather than silently assumed.
/// </para>
/// <para>
/// Each selected hour bids or charges at the device's full nameplate rate, never a partial
/// amount: how many hours are selected (not how much per hour) is what state-of-charge limits -
/// this keeps "higher price never reduces quantity offered" trivially true per hour (a hotter
/// price can only move an hour into the selected set, never out of it) rather than depending on
/// where it falls in a running, order-dependent allocation.
/// </para>
/// </summary>
public static class EnergyBidder
{
    public static EnergyBidPlan Plan(
        ulong firstBidId,
        IReadOnlyList<HourPrice> hours,
        float maxDischargeKw,
        float maxChargeKw,
        float availableEnergyKwh,
        float headroomKwh,
        bool circuitConstrained)
    {
        ArgumentNullException.ThrowIfNull(hours);
        ValidateNonnegative(maxDischargeKw, nameof(maxDischargeKw));
        ValidateNonnegative(maxChargeKw, nameof(maxChargeKw));
        ValidateNonnegative(availableEnergyKwh, nameof(availableEnergyKwh));
        ValidateNonnegative(headroomKwh, nameof(headroomKwh));
        if (hours.Select(hour => hour.HourStartSeconds).Distinct().Count() != hours.Count)
        {
            throw new ArgumentException("Hours must have distinct start times.", nameof(hours));
        }

        if (circuitConstrained || hours.Count == 0)
        {
            return new EnergyBidPlan([], []);
        }

        int dischargeCount = BudgetedHourCount(availableEnergyKwh, maxDischargeKw, hours.Count);
        List<HourPrice> dischargeHours =
        [
            .. hours.OrderByDescending(hour => hour.PriceUsdPerMwh).ThenBy(hour => hour.HourStartSeconds)
                .Take(dischargeCount),
        ];
        HashSet<long> dischargeStarts = [.. dischargeHours.Select(hour => hour.HourStartSeconds)];

        List<Bid> dischargeBids = [];
        ulong nextBidId = firstBidId;
        foreach (HourPrice hour in dischargeHours.OrderBy(hour => hour.HourStartSeconds))
        {
            dischargeBids.Add(new Bid
            {
                BidId = nextBidId++,
                Product = MarketProduct.DayAheadEnergy,
                IntervalStartSeconds = hour.HourStartSeconds,
                IntervalDurationSeconds = 3600,
                QuantityKw = maxDischargeKw,
                LimitPriceUsd = "0.00",
            });
        }

        List<HourPrice> remaining = [.. hours.Where(hour => !dischargeStarts.Contains(hour.HourStartSeconds))];
        int chargeCount = BudgetedHourCount(headroomKwh, maxChargeKw, remaining.Count);
        List<ChargeHour> chargeHours =
        [
            .. remaining.OrderBy(hour => hour.PriceUsdPerMwh).ThenBy(hour => hour.HourStartSeconds)
                .Take(chargeCount)
                .OrderBy(hour => hour.HourStartSeconds)
                .Select(hour => new ChargeHour(hour.HourStartSeconds, maxChargeKw)),
        ];

        return new EnergyBidPlan(dischargeBids, chargeHours);
    }

    /// <summary>How many whole hours of <paramref name="rateKw"/> fit within <paramref name="energyKwh"/>, capped at <paramref name="availableHours"/>.</summary>
    private static int BudgetedHourCount(float energyKwh, float rateKw, int availableHours) =>
        rateKw <= 0f ? 0 : Math.Min(availableHours, (int)Math.Floor(energyKwh / rateKw));

    private static void ValidateNonnegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
        {
            throw new ArgumentOutOfRangeException(name, value, "Must be finite and nonnegative.");
        }
    }
}
