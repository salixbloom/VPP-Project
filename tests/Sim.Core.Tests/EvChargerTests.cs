using CsCheck;
using Shouldly;
using Sim.Core.Devices;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// Shared machinery: run a charging session forward and report what happened.
/// </summary>
internal static class EvRun
{
    /// <param name="DeliveredKwh">Energy delivered to the vehicle over the session.</param>
    /// <param name="ShortfallKwh">Energy still owed at departure.</param>
    /// <param name="MaxPowerKw">Highest metered power seen.</param>
    /// <param name="StepsCharging">Steps on which power flowed.</param>
    /// <param name="StepsUnplugged">Steps on which the vehicle was away.</param>
    /// <param name="PowerWhileUnpluggedKw">Any power drawn while unplugged, which must be zero.</param>
    internal sealed record Result(
        double DeliveredKwh,
        double ShortfallKwh,
        float MaxPowerKw,
        int StepsCharging,
        int StepsUnplugged,
        float PowerWhileUnpluggedKw);

    /// <summary>
    /// Runs a session from <paramref name="fromSecond"/> for <paramref name="hours"/>.
    /// </summary>
    /// <param name="spec">Charger parameters.</param>
    /// <param name="session">The vehicle's session.</param>
    /// <param name="fromSecond">Sim time to start at.</param>
    /// <param name="hours">How long to run.</param>
    /// <param name="stepSeconds">Step length.</param>
    /// <param name="curtail">
    /// Optional per-step ceiling: given sim time and the need remaining, return the allowed power.
    /// </param>
    /// <returns>What the session produced.</returns>
    internal static Result Run(
        EvChargerSpec spec,
        EvSession session,
        long fromSecond,
        double hours,
        double stepSeconds = 60.0,
        Func<long, double, float>? curtail = null)
    {
        int steps = (int)Math.Round(hours * 3600.0 / stepSeconds);

        double need = session.EnergyNeededKwh;
        double delivered = 0.0;
        float maxPower = 0.0f;
        int charging = 0;
        int unplugged = 0;
        float powerWhileUnplugged = 0.0f;

        for (int i = 0; i < steps; i++)
        {
            long simTime = fromSecond + (long)(i * stepSeconds);
            float allowed = curtail?.Invoke(simTime, need) ?? float.MaxValue;

            EvChargeResult result = EvCharger.Step(
                spec, session, need, simTime, stepSeconds, allowed);

            delivered += result.DeliveredKwh;
            need = result.RemainingNeedKwh;
            maxPower = Math.Max(maxPower, result.PowerKw);

            if (result.PowerKw > 0.0f)
            {
                charging++;
            }

            if (!session.IsPluggedIn(simTime))
            {
                unplugged++;
                powerWhileUnplugged = Math.Max(powerWhileUnplugged, result.PowerKw);
            }
        }

        return new Result(
            delivered, need, maxPower, charging, unplugged, powerWhileUnplugged);
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.4's two EV property tests.
/// </summary>
[Trait("Category", "Property")]
public sealed class EvChargerPropertyTests
{
    private static readonly Gen<float> PowerKw = Gen.Float[1.0f, 12.0f];
    private static readonly Gen<float> Efficiency = Gen.Float[0.75f, 1.0f];
    private static readonly Gen<double> NeedKwh = Gen.Double[0.0, 80.0];
    private static readonly Gen<long> ArrivalSecond = Gen.Long[0, 86_400];
    private static readonly Gen<long> DwellSeconds = Gen.Long[600, 20 * 3600];
    private static readonly Gen<double> StepSeconds = Gen.Double[1.0, 900.0];

    /// <summary>
    /// <c>PLAN.md</c> 1.4 property: "energy delivered never exceeds what the vehicle needs."
    /// </summary>
    [Fact]
    public void Energy_delivered_never_exceeds_what_the_vehicle_needs()
    {
        Gen.Select(PowerKw, Efficiency, NeedKwh, ArrivalSecond, DwellSeconds, StepSeconds)
            .Sample((powerKw, efficiency, needKwh, arrival, dwell, stepSeconds) =>
            {
                EvChargerSpec spec = new(powerKw, efficiency);
                EvSession session = new(arrival, arrival + dwell, needKwh);

                // Run well past departure so the whole session plus an idle tail is covered.
                EvRun.Result run = EvRun.Run(
                    spec, session, arrival, (dwell / 3600.0) + 2.0, stepSeconds);

                double tolerance = 1e-6 * Math.Max(1.0, needKwh);

                // Delivered may be less than needed - a short dwell or a slow charger - but never
                // more, and the remaining need must reconcile exactly.
                return run.DeliveredKwh <= needKwh + tolerance
                    && run.ShortfallKwh >= -tolerance
                    && Math.Abs((run.DeliveredKwh + run.ShortfallKwh) - needKwh) <= tolerance;
            });
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.4 property: "charging only happens while plugged in."
    /// </summary>
    [Fact]
    public void Charging_only_happens_while_plugged_in()
    {
        Gen.Select(PowerKw, Efficiency, NeedKwh, ArrivalSecond, DwellSeconds, StepSeconds)
            .Sample((powerKw, efficiency, needKwh, arrival, dwell, stepSeconds) =>
            {
                EvChargerSpec spec = new(powerKw, efficiency);
                EvSession session = new(arrival, arrival + dwell, needKwh);

                // Start BEFORE arrival and finish after departure, so both the absent periods are
                // covered rather than only the trailing one.
                EvRun.Result run = EvRun.Run(
                    spec, session, arrival - (3 * 3600), (dwell / 3600.0) + 6.0, stepSeconds);

                return run.StepsUnplugged > 0 && run.PowerWhileUnpluggedKw == 0.0f;
            });
    }

    /// <summary>
    /// Power must never exceed the rating. Not a named <c>PLAN.md</c> line for the EV, but the same
    /// bound its battery sibling has, and the thing a curtailment ceiling could silently break.
    /// </summary>
    [Fact]
    public void Power_never_exceeds_the_rating_or_goes_negative()
    {
        Gen.Select(PowerKw, Efficiency, NeedKwh, ArrivalSecond, DwellSeconds, StepSeconds)
            .Sample((powerKw, efficiency, needKwh, arrival, dwell, stepSeconds) =>
            {
                EvChargerSpec spec = new(powerKw, efficiency);
                EvSession session = new(arrival, arrival + dwell, needKwh);

                EvRun.Result run = EvRun.Run(
                    spec, session, arrival, (dwell / 3600.0) + 1.0, stepSeconds);

                return run.MaxPowerKw <= powerKw + 1e-4f && run.MaxPowerKw >= 0.0f;
            });
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.4's two EV unit tests, plus the slack arithmetic they rest on.
/// </summary>
[Trait("Category", "Unit")]
public sealed class EvChargerUnitTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.4 unit: "with no interference, the vehicle meets its departure target."
    /// </summary>
    [Fact]
    public void With_no_interference_the_vehicle_meets_its_departure_target()
    {
        EvChargerSpec spec = EvChargerSpec.Level2;
        spec.Validate();

        // Home at 18:00, leaves at 07:00: 13 hours to put in 30 kWh, which a 7.4 kW charger does
        // in about 4.5 hours. Comfortable slack, which is the normal case.
        long arrival = 18 * 3600;
        long departure = arrival + (13 * 3600);
        EvSession session = new(arrival, departure, EnergyNeededKwh: 30.0);

        EvRun.Result run = EvRun.Run(spec, session, arrival, hours: 13.0);

        Tolerance.ShouldBeClose(30.0, run.DeliveredKwh, "energy delivered", relative: 1e-6);
        run.ShortfallKwh.ShouldBeLessThan(1e-6, "the vehicle should leave with its full need met");
        run.MaxPowerKw.ShouldBe(spec.MaxPowerKw, 1e-4f);

        // It should finish early rather than trickling to the deadline, which is what creates the
        // flexibility the next test spends.
        double hoursCharging = run.StepsCharging / 60.0;
        hoursCharging.ShouldBeLessThan(6.0);
        hoursCharging.ShouldBeGreaterThan(4.0);
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.4 unit: "pausing charging during a dispatch still meets the departure target
    /// when enough time is left."
    /// <para>
    /// The whole EV flexibility story in one test: the pause has to be real, long, and chosen using
    /// the slack rather than guessed.
    /// </para>
    /// </summary>
    [Fact]
    public void Pausing_during_a_dispatch_still_meets_the_target_when_there_is_slack()
    {
        EvChargerSpec spec = EvChargerSpec.Level2;

        long arrival = 18 * 3600;
        long departure = arrival + (13 * 3600);
        EvSession session = new(arrival, departure, EnergyNeededKwh: 30.0);

        // A four-hour evening pause, exactly when a utility would want one.
        long pauseFrom = arrival;
        long pauseUntil = arrival + (4 * 3600);

        int pausedSteps = 0;

        EvRun.Result run = EvRun.Run(
            spec,
            session,
            arrival,
            hours: 13.0,
            curtail: (simTime, need) =>
            {
                if (simTime < pauseFrom || simTime >= pauseUntil)
                {
                    return float.MaxValue;
                }

                // Only honour the pause while slack remains. This is the discipline a VPP has to
                // apply, and the reason MinimumPowerToMeetDeadlineKw is public: curtail on a
                // measured margin, not on hope.
                if (EvCharger.CanStillMeetDeadline(spec, session, need, simTime))
                {
                    pausedSteps++;
                    return 0.0f;
                }

                return float.MaxValue;
            });

        // The pause must actually have happened, or this test proves nothing about dispatch.
        pausedSteps.ShouldBeGreaterThan(200, "the four-hour pause should have been honoured");

        // And the driver must still leave with a full charge.
        Tolerance.ShouldBeClose(30.0, run.DeliveredKwh, "energy delivered", relative: 1e-6);
        run.ShortfallKwh.ShouldBeLessThan(1e-6);
    }

    /// <summary>
    /// The other side of the same coin, and the reason the guard is not optional: with too little
    /// time left, the pause must be refused rather than honoured, or the driver is left short.
    /// </summary>
    [Fact]
    public void A_pause_is_refused_when_there_is_no_slack_left()
    {
        EvChargerSpec spec = EvChargerSpec.Level2;

        // The dwell is derived rather than guessed, because guessing got it wrong: 30 kWh at 90%
        // efficiency is 33.33 kWh metered, which at 7.4 kW takes 4.505 hours - so a "4.5 hour"
        // dwell is marginally INFEASIBLE, not marginally feasible. Deriving it from the arithmetic
        // and adding 2% makes the margin explicit and the test robust to a spec change.
        const double NeedKwh = 30.0;
        double minimumHours = NeedKwh / spec.ChargeEfficiency / spec.MaxPowerKw;
        minimumHours.ShouldBe(4.505, 0.01);

        long arrival = 2 * 3600;
        long departure = arrival + (long)(minimumHours * 1.02 * 3600);
        EvSession session = new(arrival, departure, NeedKwh);

        EvCharger.CanStillMeetDeadline(spec, session, NeedKwh, arrival)
            .ShouldBeTrue("the session should start with just barely enough time");

        int refusedSteps = 0;

        EvRun.Result run = EvRun.Run(
            spec,
            session,
            arrival,
            hours: minimumHours * 1.02,
            curtail: (simTime, need) =>
            {
                // A dispatch that asks for a pause at every single step.
                if (EvCharger.CanStillMeetDeadline(spec, session, need, simTime))
                {
                    return 0.0f;
                }

                refusedSteps++;
                return float.MaxValue;
            });

        refusedSteps.ShouldBeGreaterThan(
            0, "with almost no slack, the pause must be refused rather than honoured");

        // The driver still leaves with nearly everything. Not exactly everything: the 2% slack is
        // genuinely spendable, and honouring those steps costs their energy. That is the honest
        // cost of deciding on a margin computed before a step rather than after it, and it is why
        // a real VPP keeps a reserve margin rather than curtailing to the last joule.
        run.DeliveredKwh.ShouldBeGreaterThan(
            NeedKwh * 0.97, "at most the spendable slack should be lost");
    }

    [Fact]
    public void The_minimum_power_to_meet_a_deadline_is_computed_from_real_slack()
    {
        EvChargerSpec spec = new(7.4f, 1.0f);   // unity efficiency keeps the arithmetic checkable
        long arrival = 0;
        EvSession session = new(arrival, arrival + (10 * 3600), 20.0);

        // 20 kWh over 10 hours is 2 kW.
        EvCharger.MinimumPowerToMeetDeadlineKw(spec, session, 20.0, arrival)
            .ShouldBe(2.0f, 1e-3f);

        // Halfway through with half left: still 2 kW.
        EvCharger.MinimumPowerToMeetDeadlineKw(spec, session, 10.0, arrival + (5 * 3600))
            .ShouldBe(2.0f, 1e-3f);

        // Nothing needed: no power needed.
        EvCharger.MinimumPowerToMeetDeadlineKw(spec, session, 0.0, arrival).ShouldBe(0.0f);

        // Past the deadline with energy owed: infinity, not a big finite number. A finite answer
        // would read as "charge harder" when the truthful answer is "too late".
        EvCharger.MinimumPowerToMeetDeadlineKw(spec, session, 5.0, session.DepartureSecond)
            .ShouldBe(float.PositiveInfinity);
        EvCharger.CanStillMeetDeadline(spec, session, 5.0, session.DepartureSecond)
            .ShouldBeFalse();

        // Efficiency raises the metered requirement, because the losses are real.
        EvChargerSpec lossy = new(7.4f, 0.5f);
        EvCharger.MinimumPowerToMeetDeadlineKw(lossy, session, 20.0, arrival)
            .ShouldBe(4.0f, 1e-3f);
    }

    [Fact]
    public void Plug_in_state_and_session_arithmetic_are_right_at_the_boundaries()
    {
        EvSession session = new(100, 200, 10.0);

        session.IsPluggedIn(99).ShouldBeFalse();
        session.IsPluggedIn(100).ShouldBeTrue("arrival is inclusive");
        session.IsPluggedIn(199).ShouldBeTrue();
        session.IsPluggedIn(200).ShouldBeFalse("departure is exclusive - the car has gone");
        session.IsPluggedIn(201).ShouldBeFalse();

        session.SecondsUntilDeparture(150).ShouldBe(50.0);
        session.SecondsUntilDeparture(200).ShouldBe(0.0);
        session.SecondsUntilDeparture(250).ShouldBe(0.0, "never negative");
    }

    [Fact]
    public void Invalid_inputs_are_rejected()
    {
        EvSession session = new(0, 3600, 10.0);

        Should.Throw<ArgumentOutOfRangeException>(
            () => EvCharger.Step(EvChargerSpec.Level2, session, 10.0, 0, stepSeconds: 0.0));
        Should.Throw<ArgumentNullException>(
            () => EvCharger.Step(null!, session, 10.0, 0, 60.0));
        Should.Throw<ArgumentNullException>(
            () => EvCharger.MinimumPowerToMeetDeadlineKw(null!, session, 10.0, 0));
        Should.Throw<ArgumentNullException>(
            () => EvCharger.CanStillMeetDeadline(null!, session, 10.0, 0));

        Should.Throw<ArgumentOutOfRangeException>(
            () => (EvChargerSpec.Level2 with { MaxPowerKw = 0.0f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (EvChargerSpec.Level2 with { ChargeEfficiency = 1.5f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (EvChargerSpec.Level2 with { ChargeEfficiency = 0.0f }).Validate());

        EvChargerSpec.Level1.Validate();
        EvChargerSpec.Level2.Validate();

        // A negative remaining need is treated as nothing owed rather than throwing: it is
        // reachable by float drift in a long run, and crashing a city-scale simulation over a
        // -1e-18 kWh residue would be the wrong trade.
        EvCharger.Step(EvChargerSpec.Level2, session, -1.0, 0, 60.0)
            .PowerKw.ShouldBe(0.0f);
    }
}
