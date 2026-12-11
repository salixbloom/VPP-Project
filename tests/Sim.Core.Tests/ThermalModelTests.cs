using CsCheck;
using Shouldly;
using Sim.Core.Thermal;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.3's analytical tests for the 1R1C model: the three that compare
/// <see cref="ThermalModel"/> against answers known independently of it.
/// <para>
/// One class per category, which is <c>PLAN.md</c>'s category table taken literally and the
/// convention already used by <c>UnitsTests</c> and <c>SimTimeProviderTests</c>. 1.2's determinism
/// and metamorphic tests were filed under <c>Unit</c> and had to be re-tagged; starting the thermal
/// tests the right way avoids repeating that.
/// </para>
/// </summary>
/// <remarks>
/// <b>Detection power measured, not assumed.</b> Replacing <see cref="ThermalModel.Step"/>'s exact
/// update with forward Euler fails <b>6 of these 7</b> and all three of the property tests below.
/// The one survivor is
/// <see cref="With_constant_inputs_temperature_converges_to_outdoor_plus_heat_times_resistance"/>,
/// and that is correct rather than a weakness: Euler at 1-hour steps against a 15-hour time
/// constant is stable and converges to the <i>same</i> steady state, so a test of the limit cannot
/// distinguish the integrators. It is <see cref="Stepping_in_pieces_equals_stepping_at_once"/> and
/// <see cref="Euler_converges_to_the_exact_update_as_the_step_shrinks"/> that carry that weight.
/// </remarks>
[Trait("Category", "Analytical")]
public sealed class ThermalModelAnalyticalTests
{
    // A plausible detached home: R = 5 °C/kW means 1 kW holds a 5 °C lift, and C = 3 kWh/°C gives a
    // 15-hour time constant. Deliberately NOT round numbers everywhere, so an arithmetic slip
    // cannot cancel out.
    private const float Resistance = 5.0f;
    private const float Capacity = 3.0f;

    /// <summary>
    /// <c>PLAN.md</c> 1.3 analytical: "with constant inputs, temperature converges to
    /// T_out + Q·R."
    /// </summary>
    [Fact]
    public void With_constant_inputs_temperature_converges_to_outdoor_plus_heat_times_resistance()
    {
        const float OutdoorC = -5.0f;
        const float HeatKw = 4.0f;

        double expected = OutdoorC + (HeatKw * Resistance);
        expected.ShouldBe(15.0, 1e-12, "the chosen numbers should give a clean target");

        float indoorC = 18.0f;

        // 200 hours is >13 time constants, so the remaining gap is exp(-13) ~ 2e-6 of the initial
        // one. Stepping rather than jumping straight to the limit is the point: it proves the
        // dynamics land there, not just that the formula for the limit is right.
        for (int hour = 0; hour < 200; hour++)
        {
            indoorC = ThermalModel.Step(
                indoorC, OutdoorC, HeatKw, Resistance, Capacity, stepSeconds: 3600.0);
        }

        Tolerance.ShouldBeClose(
            expected, indoorC, "converged indoor temperature", relative: 1e-5, absolute: 1e-4);

        // And the closed form for the limit must agree with where the dynamics went, or one of the
        // two is wrong and the test above would not say which.
        Tolerance.ShouldBeClose(
            expected,
            ThermalModel.SteadyStateC(OutdoorC, HeatKw, Resistance),
            "SteadyStateC");
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.3 analytical: "exact update matches the closed-form solution at any step
    /// size."
    /// <para>
    /// Expressed as composition, because comparing the implementation to a re-typed copy of its own
    /// formula would prove nothing. The exact solution is a semigroup - <c>N</c> steps of
    /// <c>dt</c> must equal one step of <c>N·dt</c> - and that is a property no approximate
    /// integrator has. Euler, for instance, fails it outright. So this discriminates between an
    /// exact update and an approximate one, which is what the PLAN item is actually asking.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Every row must have <c>steps &gt;= 2</c>, or the two sides of the comparison are the same
    /// call and the row asserts nothing. Two earlier rows used <c>steps: 1</c> for "one hour at
    /// once" and "two hours at once", and the Euler probe below passed them both - which is how
    /// that was caught. Large step sizes are still covered, by taking few large pieces rather than
    /// one: the 1,800 s and 3,600 s rows both exceed any sane Euler stability limit for a 15-hour
    /// time constant while still composing.
    /// </remarks>
    [Theory]
    [InlineData(1.0, 3600)]       // 1 s steps for an hour: the reference engine's cadence
    [InlineData(60.0, 60)]        // 1 min
    [InlineData(300.0, 12)]       // 5 min: decision 0004's market interval
    [InlineData(1800.0, 4)]       // 30 min steps over two hours
    [InlineData(3600.0, 24)]      // 1 h steps over a full day
    public void Stepping_in_pieces_equals_stepping_at_once(double stepSeconds, int steps)
    {
        steps.ShouldBeGreaterThan(
            1, "a single-step row compares a call against itself and proves nothing");

        const float StartC = 21.5f;
        const float OutdoorC = 2.0f;
        const float HeatKw = 1.25f;

        float piecewise = StartC;
        for (int i = 0; i < steps; i++)
        {
            piecewise = ThermalModel.Step(
                piecewise, OutdoorC, HeatKw, Resistance, Capacity, stepSeconds);
        }

        float atOnce = ThermalModel.Step(
            StartC, OutdoorC, HeatKw, Resistance, Capacity, stepSeconds * steps);

        // float state, so the bound is single-precision: the accumulated rounding over 3,600 steps
        // is the real error floor here, not the model.
        Tolerance.ShouldBeClose(
            atOnce,
            piecewise,
            $"{steps} steps of {stepSeconds}s vs one step of {stepSeconds * steps}s",
            relative: 1e-5,
            absolute: 1e-4);
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.3 analytical: "a fine-step Euler integration converges to the exact update
    /// as the step shrinks."
    /// <para>
    /// This is the one that validates the exact update against a genuinely independent integrator,
    /// written here in the test. Forward Euler is first-order, so halving the step should roughly
    /// halve the error; asserting the <i>ratio</i> rather than a single error bound is what makes
    /// this a convergence test instead of a tolerance check that a wrong-but-close formula could
    /// also pass.
    /// </para>
    /// </summary>
    [Fact]
    public void Euler_converges_to_the_exact_update_as_the_step_shrinks()
    {
        const float StartC = 15.0f;
        const float OutdoorC = -10.0f;
        const float HeatKw = 3.0f;
        const double TotalSeconds = 3600.0;

        double exact = ThermalModel.Step(
            StartC, OutdoorC, HeatKw, Resistance, Capacity, TotalSeconds);

        double previousError = double.NaN;

        // 60 s down to ~0.23 s over one hour.
        foreach (int steps in new[] { 60, 240, 960, 3_840, 15_360 })
        {
            double euler = EulerIntegrate(StartC, OutdoorC, HeatKw, TotalSeconds, steps);
            double error = Math.Abs(euler - exact);

            if (!double.IsNaN(previousError))
            {
                // Step shrinks 4x each time, so a first-order method should cut the error ~4x.
                // Allowing 2.5x leaves room for the constant without accepting no convergence.
                double ratio = previousError / error;
                ratio.ShouldBeGreaterThan(
                    2.5,
                    $"Euler error should fall with step size, but went {previousError:G6} -> " +
                    $"{error:G6} at {steps} steps");
            }

            previousError = error;
        }

        // And the finest Euler run must actually be close, not merely improving: a formula that
        // converged to the WRONG value would satisfy the ratio check above on its own.
        double finest = EulerIntegrate(StartC, OutdoorC, HeatKw, TotalSeconds, 15_360);
        Tolerance.ShouldBeClose(exact, finest, "finest Euler vs exact", relative: 1e-3);
    }

    /// <summary>
    /// Forward Euler on the same ODE, in <c>double</c> and written independently of
    /// <see cref="ThermalModel"/>: <c>dT/dt = (T_out - T)/(R·C) + Q/C</c>, with the time constant
    /// in hours so the units match decision 0002.
    /// </summary>
    private static double EulerIntegrate(
        double startC, double outdoorC, double heatKw, double totalSeconds, int steps)
    {
        double dtHours = totalSeconds / 3600.0 / steps;
        double temperature = startC;

        for (int i = 0; i < steps; i++)
        {
            double derivative =
                ((outdoorC - temperature) / (Resistance * Capacity)) + (heatKw / Capacity);
            temperature += derivative * dtHours;
        }

        return temperature;
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.3's two 1R1C property tests, over generated inputs rather than chosen ones.
/// </summary>
[Trait("Category", "Property")]
public sealed class ThermalModelPropertyTests
{
    // Spokane's record range is roughly -30 to 42 °C; indoor starts are allowed to be absurd
    // because the update must stay sane when a scenario drops a home far from equilibrium.
    private static readonly Gen<float> IndoorC = Gen.Float[-20.0f, 50.0f];
    private static readonly Gen<float> OutdoorC = Gen.Float[-35.0f, 45.0f];
    private static readonly Gen<float> HeatKw = Gen.Float[-15.0f, 15.0f];

    // R and C span loose-to-tight construction and light-to-heavy mass, staying strictly positive.
    private static readonly Gen<float> Resistance = Gen.Float[0.5f, 20.0f];
    private static readonly Gen<float> Capacity = Gen.Float[0.5f, 12.0f];
    private static readonly Gen<double> StepSeconds = Gen.Double[1.0, 86_400.0];

    /// <summary>
    /// <c>PLAN.md</c> 1.3 property: "indoor temperature never moves past the target the physics
    /// allows (no overshoot from the update itself)."
    /// <para>
    /// The reachable target is <see cref="ThermalModel.SteadyStateC"/>. Monotone decay towards it
    /// means the result must lie in the closed interval between where the home started and where
    /// it is heading - never beyond. This is the property that makes the step size a free choice:
    /// an Euler step larger than the time constant overshoots and then oscillates, and this test
    /// is what would catch a regression back to one.
    /// </para>
    /// </summary>
    [Fact]
    public void The_update_never_overshoots_the_reachable_steady_state()
    {
        Gen.Select(IndoorC, OutdoorC, HeatKw, Resistance, Capacity, StepSeconds)
            .Sample((indoor, outdoor, heat, resistance, capacity, step) =>
            {
                float next = ThermalModel.Step(indoor, outdoor, heat, resistance, capacity, step);
                double steady = ThermalModel.SteadyStateC(outdoor, heat, resistance);

                double low = Math.Min(indoor, steady);
                double high = Math.Max(indoor, steady);

                // A float-sized slack: the result is rounded to float, so a value exactly at an
                // endpoint can land a rounding step outside the double-precision interval.
                double slack = 1e-3 * Math.Max(1.0, Math.Max(Math.Abs(low), Math.Abs(high)));

                return next >= low - slack && next <= high + slack;
            });
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.3 property: "with HVAC off, indoor temperature moves monotonically toward
    /// outdoor temperature."
    /// </summary>
    [Fact]
    public void With_no_heat_the_home_drifts_monotonically_towards_outdoors()
    {
        Gen.Select(IndoorC, OutdoorC, Resistance, Capacity, StepSeconds)
            .Sample((indoor, outdoor, resistance, capacity, step) =>
            {
                float next = ThermalModel.Step(
                    indoor, outdoor, netHeatKw: 0.0f, resistance, capacity, step);

                double gapBefore = Math.Abs((double)indoor - outdoor);
                double gapAfter = Math.Abs((double)next - outdoor);

                double slack = 1e-3 * Math.Max(1.0, gapBefore);

                // The gap must shrink (or hold, when it is already zero or the step is tiny
                // relative to the time constant), and must never change sign - crossing outdoor
                // temperature would be overshoot.
                bool closer = gapAfter <= gapBefore + slack;
                bool sameSide = indoor >= outdoor
                    ? next >= outdoor - slack
                    : next <= outdoor + slack;

                return closer && sameSide;
            });
    }

    /// <summary>
    /// Not a <c>PLAN.md</c> item, but the guard that keeps the two above from passing vacuously:
    /// with zero heat and a step comparable to the time constant, the home must actually move a
    /// meaningful fraction of the way. 1.2 shipped two tests that held over an all-zero state and
    /// proved nothing; this is the same class of guard, added up front this time.
    /// </summary>
    [Fact]
    public void A_step_of_one_time_constant_closes_most_of_the_gap()
    {
        const float Indoor = 20.0f;
        const float Outdoor = 0.0f;
        const float R = 5.0f;
        const float C = 3.0f;

        // One time constant is R*C = 15 hours, over which exp(-1) ~ 36.8% of the gap remains.
        float next = ThermalModel.Step(
            Indoor, Outdoor, netHeatKw: 0.0f, R, C, stepSeconds: R * C * 3600.0);

        Tolerance.ShouldBeClose(
            Indoor * Math.Exp(-1.0), next, "temperature after one time constant", relative: 1e-5);

        ThermalModel.DecayFactor(R, C, R * C * 3600.0)
            .ShouldBe(Math.Exp(-1.0), 1e-12, "one time constant should leave exp(-1) of the gap");
    }
}
