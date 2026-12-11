using CsCheck;
using Shouldly;
using Sim.Core.Devices;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// <c>PLAN.md</c> 1.4's battery property tests: conservation and the two bounds.
/// </summary>
[Trait("Category", "Property")]
public sealed class BatteryPropertyTests
{
    // Spans real products: a small 5 kWh unit to a large 40 kWh one, trickle to fast power, and
    // efficiencies from mediocre to excellent. Reserve from none to half the pack.
    private static readonly Gen<double> CapacityKwh = Gen.Double[2.0, 40.0];
    private static readonly Gen<float> PowerKw = Gen.Float[0.5f, 12.0f];
    private static readonly Gen<float> Efficiency = Gen.Float[0.70f, 1.0f];
    private static readonly Gen<float> Reserve = Gen.Float[0.0f, 0.5f];
    private static readonly Gen<double> StepSeconds = Gen.Double[1.0, 3600.0];

    // Requests deliberately exceed any rated power in the generators above, so the clamping paths
    // are exercised rather than only the comfortable middle.
    private static readonly Gen<float> RequestKw = Gen.Float[-30.0f, 30.0f];

    private static Gen<(BatterySpec Spec, double StoredKwh)> SpecAndCharge =>
        Gen.Select(CapacityKwh, PowerKw, PowerKw, Efficiency, Efficiency, Reserve, Gen.Double[0.0, 1.0])
            .Select(t =>
            {
                BatterySpec spec = new(t.Item1, t.Item2, t.Item3, t.Item4, t.Item5, t.Item6);

                // State of charge as a fraction of capacity, so a generated battery is always in a
                // legal state to begin with - starting outside the bounds would test recovery from
                // a corrupt state, which is a different question.
                double stored = t.Item7 * spec.CapacityKwh;
                return (spec, stored);
            });

    /// <summary>
    /// <c>PLAN.md</c> 1.4 conservation: "energy in × charge efficiency − energy out ÷ discharge
    /// efficiency = change in stored energy."
    /// <para>
    /// This is the test that fixes the efficiency convention, so it is checked against the metered
    /// power the battery actually produced rather than against the request - a curtailed request
    /// must still conserve.
    /// </para>
    /// </summary>
    [Fact]
    public void Energy_in_and_out_reconcile_with_the_change_in_stored_energy()
    {
        Gen.Select(SpecAndCharge, RequestKw, StepSeconds)
            .Sample((state, requestKw, stepSeconds) =>
            {
                (BatterySpec spec, double storedKwh) = state;
                BatteryResult result = Battery.Apply(spec, storedKwh, requestKw, stepSeconds);

                double hours = stepSeconds / 3600.0;
                double expectedChange = result.PowerKw > 0.0f
                    ? result.PowerKw * hours * spec.ChargeEfficiency
                    : result.PowerKw * hours / spec.DischargeEfficiency;

                double actualChange = result.StoredKwh - storedKwh;

                // Absolute tolerance scaled by capacity: the quantities are energies in kWh and a
                // 40 kWh pack carries more absolute float error than a 2 kWh one.
                double tolerance = 1e-6 * Math.Max(1.0, spec.CapacityKwh);
                return Math.Abs(expectedChange - actualChange) <= tolerance;
            });
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.4 property: "state of charge always stays within [reserve floor, capacity]."
    /// </summary>
    [Fact]
    public void State_of_charge_stays_between_the_reserve_floor_and_capacity()
    {
        Gen.Select(SpecAndCharge, RequestKw, StepSeconds)
            .Sample((state, requestKw, stepSeconds) =>
            {
                (BatterySpec spec, double storedKwh) = state;
                BatteryResult result = Battery.Apply(spec, storedKwh, requestKw, stepSeconds);

                double tolerance = 1e-9 * Math.Max(1.0, spec.CapacityKwh);

                // The floor binds only downwards. A battery generated below its own floor - legal,
                // since the floor is a discharge limit rather than a physical bound - must not be
                // forced up by a charge request it never made.
                double floor = Math.Min(spec.ReserveFloorKwh, storedKwh);

                return result.StoredKwh >= floor - tolerance
                    && result.StoredKwh <= spec.CapacityKwh + tolerance;
            });
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.4 property: "power never exceeds rated limits."
    /// </summary>
    [Fact]
    public void Power_never_exceeds_the_rated_limits()
    {
        Gen.Select(SpecAndCharge, RequestKw, StepSeconds)
            .Sample((state, requestKw, stepSeconds) =>
            {
                (BatterySpec spec, double storedKwh) = state;
                BatteryResult result = Battery.Apply(spec, storedKwh, requestKw, stepSeconds);

                const float Tolerance = 1e-4f;

                bool withinRating = result.PowerKw <= spec.MaxChargeKw + Tolerance
                    && result.PowerKw >= -spec.MaxDischargeKw - Tolerance;

                // Direction must also never flip: a charge request must not produce discharge.
                bool sameDirection = Math.Sign(result.PowerKw) == Math.Sign(requestKw)
                    || result.PowerKw == 0.0f;

                return withinRating && sameDirection;
            });
    }

    /// <summary>
    /// Not a <c>PLAN.md</c> line, but the guard that stops the three above passing vacuously. A
    /// battery that always returned zero power and an unchanged state of charge satisfies
    /// conservation, both bounds and the direction check. 1.2 shipped two tests with exactly that
    /// shape and 1.3 nearly shipped a third, so the guard is written up front this time.
    /// </summary>
    [Fact]
    public void A_reasonable_request_actually_moves_energy()
    {
        BatterySpec spec = BatterySpec.Typical;
        double half = spec.CapacityKwh * 0.5;

        BatteryResult charging = Battery.Apply(spec, half, requestKw: 3.0f, stepSeconds: 900.0);
        charging.PowerKw.ShouldBe(3.0f, 1e-4f);
        charging.StoredKwh.ShouldBeGreaterThan(half);
        charging.CurtailedKw.ShouldBe(0.0f, 1e-4f);

        BatteryResult discharging = Battery.Apply(spec, half, requestKw: -3.0f, stepSeconds: 900.0);
        discharging.PowerKw.ShouldBe(-3.0f, 1e-4f);
        discharging.StoredKwh.ShouldBeLessThan(half);
        discharging.CurtailedKw.ShouldBe(0.0f, 1e-4f);

        // And a round trip must lose energy, or the efficiency convention is not being applied.
        BatteryResult back = Battery.Apply(
            spec, charging.StoredKwh, requestKw: -3.0f, stepSeconds: 900.0);
        back.StoredKwh.ShouldBeLessThan(half);
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.4's battery unit test, plus the mode behaviours.
/// </summary>
[Trait("Category", "Unit")]
public sealed class BatteryUnitTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.4 unit: "a discharge command at a full battery delivers exactly the rated
    /// power until the reserve floor, then stops."
    /// </summary>
    [Fact]
    public void A_full_battery_discharges_at_rated_power_until_the_floor_then_stops()
    {
        BatterySpec spec = BatterySpec.Typical;
        spec.Validate();

        double stored = spec.CapacityKwh;
        const double StepSeconds = 60.0;

        int fullPowerSteps = 0;
        int partialSteps = 0;
        int zeroSteps = 0;
        double delivered = 0.0;

        // Four hours is comfortably longer than the pack can sustain 5 kW, so the run must cover
        // all three phases rather than ending while still at full power.
        for (int i = 0; i < 4 * 60; i++)
        {
            BatteryResult result = Battery.Apply(spec, stored, -spec.MaxDischargeKw, StepSeconds);
            stored = result.StoredKwh;
            delivered += -result.PowerKw * StepSeconds / 3600.0;

            float magnitude = -result.PowerKw;
            if (Math.Abs(magnitude - spec.MaxDischargeKw) < 1e-4f)
            {
                fullPowerSteps++;
                // While at full power nothing may be curtailed.
                result.CurtailedKw.ShouldBe(0.0f, 1e-4f);
            }
            else if (magnitude > 1e-4f)
            {
                partialSteps++;
            }
            else
            {
                zeroSteps++;
                result.CurtailedKw.ShouldBe(spec.MaxDischargeKw, 1e-4f);
            }
        }

        // "Exactly the rated power": a long run of full-power steps, not a gentle taper.
        fullPowerSteps.ShouldBeGreaterThan(100);

        // "Then stops": it must have reached zero and stayed there.
        zeroSteps.ShouldBeGreaterThan(0, "the battery should have hit its floor and stopped");

        // At most one step straddles the boundary, which is unavoidable with discrete steps.
        partialSteps.ShouldBeLessThanOrEqualTo(
            1, "there should be no taper, just one boundary step");

        // It stopped at the floor, not at empty.
        Tolerance.ShouldBeClose(
            spec.ReserveFloorKwh, stored, "final state of charge", relative: 1e-6);

        // And the energy delivered matches the usable energy through the discharge efficiency.
        double expected =
            (spec.CapacityKwh - spec.ReserveFloorKwh) * spec.DischargeEfficiency;
        Tolerance.ShouldBeClose(expected, delivered, "delivered energy", relative: 1e-4);
    }

    [Fact]
    public void Self_consumption_drives_the_homes_net_load_towards_zero()
    {
        BatterySpec spec = BatterySpec.Typical;
        double half = spec.CapacityKwh * 0.5;

        // Home exporting 3 kW: the battery should absorb it.
        BatteryResult absorbing = Battery.Step(
            spec, half, BatteryMode.SelfConsumption,
            homeNetKwBeforeBattery: -3.0f, dispatchKw: 0.0f, stepSeconds: 60.0);
        absorbing.PowerKw.ShouldBe(3.0f, 1e-4f);

        // Home importing 2 kW: the battery should cover it.
        BatteryResult covering = Battery.Step(
            spec, half, BatteryMode.SelfConsumption,
            homeNetKwBeforeBattery: 2.0f, dispatchKw: 0.0f, stepSeconds: 60.0);
        covering.PowerKw.ShouldBe(-2.0f, 1e-4f);

        // Balanced home: nothing to do.
        Battery.Step(
            spec, half, BatteryMode.SelfConsumption,
            homeNetKwBeforeBattery: 0.0f, dispatchKw: 0.0f, stepSeconds: 60.0)
            .PowerKw.ShouldBe(0.0f);

        // A load far beyond the rating is covered only up to the rating, and the rest is reported
        // as curtailed rather than silently dropped.
        BatteryResult saturated = Battery.Step(
            spec, half, BatteryMode.SelfConsumption,
            homeNetKwBeforeBattery: 20.0f, dispatchKw: 0.0f, stepSeconds: 60.0);
        saturated.PowerKw.ShouldBe(-spec.MaxDischargeKw, 1e-4f);
        saturated.CurtailedKw.ShouldBeGreaterThan(14.0f);
    }

    [Fact]
    public void Backup_mode_charges_to_full_and_never_discharges()
    {
        BatterySpec spec = BatterySpec.Typical;

        // Below full: charges, regardless of what the home is doing.
        Battery.Step(
            spec, spec.CapacityKwh * 0.5, BatteryMode.Backup,
            homeNetKwBeforeBattery: 5.0f, dispatchKw: -5.0f, stepSeconds: 60.0)
            .PowerKw.ShouldBe(spec.MaxChargeKw, 1e-4f);

        // At full: idles rather than cycling.
        Battery.Step(
            spec, spec.CapacityKwh, BatteryMode.Backup,
            homeNetKwBeforeBattery: 5.0f, dispatchKw: -5.0f, stepSeconds: 60.0)
            .PowerKw.ShouldBe(0.0f, 1e-4f);

        // The point of the mode: it ignores both a home load and a VPP command. A backup battery
        // that discharged on dispatch would be counted twice - once as reserve and once as
        // flexibility - which is the error this mode exists to prevent.
        Battery.Step(
            spec, spec.CapacityKwh, BatteryMode.Backup,
            homeNetKwBeforeBattery: 0.0f, dispatchKw: -5.0f, stepSeconds: 60.0)
            .PowerKw.ShouldBe(0.0f, 1e-4f);
    }

    [Fact]
    public void Vpp_dispatch_is_obeyed_but_still_clamped_by_the_devices_limits()
    {
        BatterySpec spec = BatterySpec.Typical;
        double half = spec.CapacityKwh * 0.5;

        Battery.Step(
            spec, half, BatteryMode.VppDispatch,
            homeNetKwBeforeBattery: 0.0f, dispatchKw: -4.0f, stepSeconds: 60.0)
            .PowerKw.ShouldBe(-4.0f, 1e-4f);

        // A command beyond the rating is clamped, not honoured. Decision 0039's step 4 applies
        // dispatch BEFORE physics precisely so that physics gets the last word.
        BatteryResult clamped = Battery.Step(
            spec, half, BatteryMode.VppDispatch,
            homeNetKwBeforeBattery: 0.0f, dispatchKw: -50.0f, stepSeconds: 60.0);
        clamped.PowerKw.ShouldBe(-spec.MaxDischargeKw, 1e-4f);
        clamped.CurtailedKw.ShouldBeGreaterThan(44.0f);

        // A command at an empty battery delivers nothing and says so.
        BatteryResult empty = Battery.Step(
            spec, spec.ReserveFloorKwh, BatteryMode.VppDispatch,
            homeNetKwBeforeBattery: 0.0f, dispatchKw: -5.0f, stepSeconds: 60.0);
        empty.PowerKw.ShouldBe(0.0f, 1e-4f);
        empty.CurtailedKw.ShouldBe(5.0f, 1e-4f);
    }

    [Fact]
    public void Idle_does_nothing_and_an_unknown_mode_is_rejected()
    {
        BatterySpec spec = BatterySpec.Typical;

        Battery.Step(
            spec, spec.CapacityKwh * 0.5, BatteryMode.Idle,
            homeNetKwBeforeBattery: 5.0f, dispatchKw: 5.0f, stepSeconds: 60.0)
            .PowerKw.ShouldBe(0.0f);

        Should.Throw<ArgumentOutOfRangeException>(() => Battery.Step(
            spec, 1.0, (BatteryMode)99, 0.0f, 0.0f, 60.0));
    }

    [Fact]
    public void The_spec_rejects_impossible_parameters()
    {
        // Efficiency above 1 would create energy, and conservation is checked against these same
        // numbers so no later test would necessarily notice.
        Should.Throw<ArgumentOutOfRangeException>(
            () => (BatterySpec.Typical with { ChargeEfficiency = 1.5f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (BatterySpec.Typical with { DischargeEfficiency = 0.0f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (BatterySpec.Typical with { CapacityKwh = 0.0 }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (BatterySpec.Typical with { ReserveFloorFraction = 1.0f }).Validate());
        Should.Throw<ArgumentOutOfRangeException>(
            () => (BatterySpec.Typical with { MaxChargeKw = -1.0f }).Validate());

        BatterySpec.Typical.Validate();
        BatterySpec.Typical.RoundTripEfficiency.ShouldBeInRange(0.85f, 0.95f);
    }

    [Fact]
    public void Steps_and_windows_reject_non_positive_durations_and_null_specs()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => Battery.Apply(BatterySpec.Typical, 5.0, 1.0f, stepSeconds: 0.0));
        Should.Throw<ArgumentOutOfRangeException>(
            () => Battery.DeliverableEnergyKwh(BatterySpec.Typical, 5.0, windowSeconds: -1.0));
        Should.Throw<ArgumentNullException>(() => Battery.Apply(null!, 5.0, 1.0f, 60.0));
        Should.Throw<ArgumentNullException>(
            () => Battery.Request(null!, 5.0, BatteryMode.Idle, 0.0f, 0.0f));
        Should.Throw<ArgumentNullException>(
            () => Battery.DeliverableEnergyKwh(null!, 5.0, 60.0));
    }
}

/// <summary>
/// <c>PLAN.md</c> 1.4's battery metamorphic test.
/// </summary>
[Trait("Category", "Metamorphic")]
public sealed class BatteryMetamorphicTests
{
    /// <summary>
    /// <c>PLAN.md</c> 1.4 metamorphic: "doubling capacity never reduces the energy deliverable in a
    /// dispatch window."
    /// <para>
    /// State of charge is held at the same <i>fraction</i> when capacity doubles, which is the
    /// natural reading - a bigger pack at the same percentage holds more energy. Holding it at the
    /// same absolute kWh would make the comparison about the reserve floor instead, since a
    /// fractional floor rises with capacity.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData(0.25)]
    [InlineData(0.50)]
    [InlineData(1.00)]
    public void Doubling_capacity_never_reduces_deliverable_energy(double chargeFraction)
    {
        const double WindowSeconds = 2 * 3600.0;

        double previous = -1.0;
        double smallest = double.NaN;
        double largest = double.NaN;

        foreach (double capacity in new[] { 5.0, 10.0, 20.0, 40.0 })
        {
            BatterySpec spec = BatterySpec.Typical with { CapacityKwh = capacity };

            // Rated power is held fixed on purpose: this test is about capacity, and letting power
            // scale with it would confound the two.
            double deliverable = Battery.DeliverableEnergyKwh(
                spec, capacity * chargeFraction, WindowSeconds);

            deliverable.ShouldBeGreaterThanOrEqualTo(
                previous, $"a {capacity} kWh pack delivered less than a smaller one");

            if (double.IsNaN(smallest))
            {
                smallest = deliverable;
            }

            largest = deliverable;
            previous = deliverable;
        }

        largest.ShouldBeGreaterThan(0.0, "the largest pack should deliver something");

        // STRICTNESS GUARD, and it is the point of this test rather than a nicety. Monotonicity
        // alone is satisfied by a constant, so an implementation that ignored capacity entirely
        // would pass every assertion above - verified by probe: returning only the power-limited
        // figure left all 15 metamorphic tests green. The smallest pack is energy-limited here, so
        // it MUST deliver strictly less than the largest.
        largest.ShouldBeGreaterThan(
            smallest,
            "deliverable energy must actually respond to capacity, not merely fail to decrease");
    }

    /// <summary>
    /// The same property through the integrated step loop rather than the closed-form helper,
    /// because the helper could agree with itself while the step loop disagreed with both.
    /// </summary>
    [Theory]
    [InlineData(0.50)]
    [InlineData(1.00)]
    public void Doubling_capacity_never_reduces_energy_delivered_by_stepping(double chargeFraction)
    {
        double previous = -1.0;
        double smallest = double.NaN;
        double largest = double.NaN;

        foreach (double capacity in new[] { 5.0, 10.0, 20.0, 40.0 })
        {
            BatterySpec spec = BatterySpec.Typical with { CapacityKwh = capacity };
            double stored = capacity * chargeFraction;
            double delivered = 0.0;

            for (int i = 0; i < 2 * 60; i++)
            {
                BatteryResult result = Battery.Apply(
                    spec, stored, -spec.MaxDischargeKw, stepSeconds: 60.0);
                stored = result.StoredKwh;
                delivered += -result.PowerKw / 60.0;
            }

            delivered.ShouldBeGreaterThanOrEqualTo(
                previous - 1e-9, $"a {capacity} kWh pack delivered less by stepping");

            if (double.IsNaN(smallest))
            {
                smallest = delivered;
            }

            largest = delivered;
            previous = delivered;
        }

        largest.ShouldBeGreaterThan(0.0);

        // Same strictness guard as above, for the same reason.
        largest.ShouldBeGreaterThan(
            smallest, "energy delivered by stepping must respond to capacity");
    }
}
