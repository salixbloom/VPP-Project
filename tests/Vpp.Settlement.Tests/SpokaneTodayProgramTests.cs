using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Settlement.Tests;

/// <summary>PLAN-phase2.md 3.3: "payments = delivered energy × rate, exactly."</summary>
[Trait("Category", "Financial")]
public sealed class SpokaneTodayProgramTests
{
    [Fact]
    public void Payment_is_exactly_delivered_energy_times_the_configured_rate()
    {
        PeakEvent peakEvent = new(StartSeconds: 100, EndSeconds: 400);

        UtilityEventPayment payment = SpokaneTodayProgram.Pay(
            peakEvent, deliveredKwh: 12.5m, ratePerKwh: 0.35m);

        payment.PaymentUsd.ShouldBe(4.375m);
        payment.DeliveredKwh.ShouldBe(12.5m);
        payment.EventStartSeconds.ShouldBe(100L);
        payment.EventEndSeconds.ShouldBe(400L);
    }

    [Fact]
    public void Zero_delivery_pays_zero_rather_than_erroring()
    {
        UtilityEventPayment payment = SpokaneTodayProgram.Pay(new PeakEvent(0, 60), 0m, 0.35m);

        payment.PaymentUsd.ShouldBe(0m);
    }

    [Fact]
    public void A_negative_delivered_amount_pays_a_negative_amount_rather_than_being_clamped()
    {
        // A customer that drew MORE than baseline during the event (no delivery at all) is not
        // this function's problem to clamp - callers decide whether a negative payment is even
        // possible for their program; this is a pure multiplication.
        UtilityEventPayment payment = SpokaneTodayProgram.Pay(new PeakEvent(0, 60), -2m, 0.35m);

        payment.PaymentUsd.ShouldBe(-0.70m);
    }

    [Fact]
    public void A_null_peak_event_is_rejected()
    {
        Should.Throw<ArgumentNullException>(() => SpokaneTodayProgram.Pay(null!, 1m, 1m));
    }
}
