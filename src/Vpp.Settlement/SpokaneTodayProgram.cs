namespace Vpp.Settlement;

/// <summary>
/// One customer's payment for one peak event - PLAN-phase2.md 3.3's flat $/kWh program.
/// Deliberately not a <see cref="SettlementStatement"/>: that type's <c>Product</c> field is a
/// <c>Contracts.V1.MarketProduct</c>, and this program is explicitly not one of the four
/// wholesale products (3.3: "no wholesale market access in this profile") - tagging it with one
/// anyway would contradict the very thing that makes <c>SpokaneToday</c> a different program.
/// </summary>
public sealed record UtilityEventPayment(
    long EventStartSeconds, long EventEndSeconds, decimal DeliveredKwh, decimal PaymentUsd);

/// <summary>
/// PLAN-phase2.md 3.3: the <c>SpokaneToday</c> profile's own program - a utility-called peak
/// event, paid at a flat configured $/kWh rate for whatever energy a customer delivered during
/// it. No clearing step, no auction, no dependence on <c>Vpp.Market</c> at all: the rate is a
/// config value the utility sets, not something discovered against a price series.
/// </summary>
public static class SpokaneTodayProgram
{
    /// <summary>
    /// Pays exactly <paramref name="deliveredKwh"/> × <paramref name="ratePerKwh"/> - PLAN 3.3's
    /// own test: "payments = delivered energy × rate, exactly." <paramref name="deliveredKwh"/> is
    /// ordinarily <see cref="DeliveryMeasurement.MeasuredDeliveryKwh"/>'s own result for this
    /// customer over <paramref name="peakEvent"/>'s span, but this function takes the number
    /// directly rather than the baseline/event intervals themselves, so it stays a one-line
    /// multiplication independent of how delivery was measured.
    /// </summary>
    public static UtilityEventPayment Pay(PeakEvent peakEvent, decimal deliveredKwh, decimal ratePerKwh)
    {
        ArgumentNullException.ThrowIfNull(peakEvent);

        return new UtilityEventPayment(
            peakEvent.StartSeconds, peakEvent.EndSeconds, deliveredKwh, deliveredKwh * ratePerKwh);
    }
}
