using System.Globalization;
using Contracts.V1;

namespace Vpp.Settlement;

/// <summary>
/// PLAN-phase2.md 3.2's four settlement formulas, one function per product (3.1's price units
/// differ per product - $/MWh for energy and reserves, $/MW-day for capacity - so one shared
/// formula would need a branch per product internally anyway; this keeps each product's own unit
/// conversion visible rather than hidden inside a generic function). All in <c>decimal</c>
/// throughout, including interval lengths converted via exact division rather than
/// <c>TimeSpan.TotalHours</c>'s <c>double</c>, so a settlement statement is never off by a
/// floating-point rounding error - the standard this solution already holds every other dollar
/// figure to (decision 0062).
/// </summary>
public static class Settlements
{
    private const decimal KwPerMw = 1000m;
    private const decimal SecondsPerHour = 3600m;
    private const decimal SecondsPerDay = 86_400m;

    /// <summary>
    /// Settles a day-ahead energy award plus its real-time deviation in one statement: the
    /// day-ahead leg pays <paramref name="award"/>'s own committed energy at its clearing price,
    /// and the real-time leg pays the difference between that commitment and
    /// <paramref name="measuredKwh"/> at <paramref name="realTimePriceUsdPerMwh"/> - exactly how
    /// PLAN-phase2.md 3.2 describes real-time energy ("5-minute deviations from day-ahead settled
    /// at the real-time price"), which is why real-time has no award of its own to settle against.
    /// </summary>
    public static SettlementStatement SettleEnergy(
        Award award, decimal realTimePriceUsdPerMwh, decimal measuredKwh)
    {
        ArgumentNullException.ThrowIfNull(award);
        RequireProduct(award, MarketProduct.DayAheadEnergy);

        decimal hours = award.IntervalDurationSeconds / SecondsPerHour;
        decimal dayAheadKwh = (decimal)award.AwardedKw * hours;
        decimal dayAheadRevenue = dayAheadKwh / KwPerMw * ParsePrice(award.ClearingPriceUsd);

        decimal deviationKwh = measuredKwh - dayAheadKwh;
        decimal realTimeRevenue = deviationKwh / KwPerMw * realTimePriceUsdPerMwh;

        return new SettlementStatement(
            award.Product, award.IntervalStartSeconds, award.IntervalDurationSeconds,
            dayAheadRevenue + realTimeRevenue, PenaltyUsd: 0m);
    }

    /// <summary>
    /// Settles a capacity award: paid the auction price for the committed kW over the whole
    /// delivery interval, minus a flat $/kW penalty for any shortfall during a stress event.
    /// <paramref name="measuredKwDuringStress"/> is null when no stress event occurred in this
    /// interval at all - distinct from a measured zero, which is a real, penalized shortfall.
    /// </summary>
    public static SettlementStatement SettleCapacity(
        Award award, decimal? measuredKwDuringStress, decimal penaltyUsdPerKwShortfall)
    {
        ArgumentNullException.ThrowIfNull(award);
        RequireProduct(award, MarketProduct.Capacity);

        decimal days = award.IntervalDurationSeconds / SecondsPerDay;
        decimal revenue = (decimal)award.AwardedKw / KwPerMw * days * ParsePrice(award.ClearingPriceUsd);

        decimal penalty = 0m;
        if (measuredKwDuringStress is { } measured)
        {
            decimal shortfallKw = Math.Max(0m, (decimal)award.AwardedKw - measured);
            penalty = shortfallKw * penaltyUsdPerKwShortfall;
        }

        return new SettlementStatement(
            award.Product, award.IntervalStartSeconds, award.IntervalDurationSeconds, revenue, penalty);
    }

    /// <summary>
    /// Settles a reserves award: paid the clearing price for standing by, per
    /// PLAN-phase2.md 3.2 ("paid per kW-hour available"). Whether a called reserve was actually
    /// delivered is not modeled here - 3.2 does not ask for a reserves shortfall penalty the way
    /// it explicitly does for capacity, so none is invented.
    /// </summary>
    public static SettlementStatement SettleReserves(Award award)
    {
        ArgumentNullException.ThrowIfNull(award);
        RequireProduct(award, MarketProduct.Reserves);

        decimal hours = award.IntervalDurationSeconds / SecondsPerHour;
        decimal revenue = (decimal)award.AwardedKw / KwPerMw * hours * ParsePrice(award.ClearingPriceUsd);

        return new SettlementStatement(
            award.Product, award.IntervalStartSeconds, award.IntervalDurationSeconds, revenue, PenaltyUsd: 0m);
    }

    private static void RequireProduct(Award award, MarketProduct expected)
    {
        if (award.Product != expected)
        {
            throw new ArgumentException($"Expected a {expected} award, not {award.Product}.", nameof(award));
        }
    }

    private static decimal ParsePrice(string priceUsd) =>
        decimal.Parse(priceUsd, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
}
