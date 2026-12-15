using Sim.Core.Devices;
using Sim.Core.Thermal;
using Xunit;

namespace Sim.Core.Tests;

public sealed class ModelEnergyBalanceTests
{
    [Theory]
    [InlineData(0.001)]
    [InlineData(12)]
    [Trait("Category", "Analytical")]
    public void Ev_meter_energy_splits_between_stored_energy_and_conversion_loss(double need)
    {
        EvChargerSpec spec = EvChargerSpec.Level2;
        EvChargeResult step = EvCharger.Step(spec, new EvSession(0, 3600, need), need, 0, 1);
        double drawn = step.PowerKw / 3600d;
        double conversionLoss = drawn * (1d - spec.ChargeEfficiency);

        Assert.True(drawn > 0);
        Assert.InRange(Math.Abs(drawn - (step.DeliveredKwh + conversionLoss)), 0, 1e-9);
        Assert.InRange(Math.Abs(need - (step.RemainingNeedKwh + step.DeliveredKwh)), 0, 1e-9);
    }

    [Fact]
    [Trait("Category", "Analytical")]
    public void An_unperturbed_appliance_profile_delivers_its_specified_daily_energy()
    {
        const double TargetKwh = 24;
        double energy = 0;
        for (int second = 0; second < 86_400; second++)
        {
            energy += BaseLoad.PowerKw(BaseLoadProfile.TypicalResidential, TargetKwh, second) / 3600d;
        }

        Assert.InRange(Math.Abs(energy - TargetKwh), 0, 1e-5);
    }

    [Theory]
    [InlineData(10f, 2.5f, HvacMode.Heating)]
    [InlineData(36f, -4f, HvacMode.Cooling)]
    [Trait("Category", "Analytical")]
    public void Hvac_and_internal_gains_reconcile_with_envelope_transfer_and_stored_heat(
        float outdoor, float required, HvacMode mode)
    {
        HomeArchetype archetype = HomeArchetype.StandardHeatPump;
        HvacOutput hvac = archetype.Equipment.Run(mode, outdoor, required);
        Assert.True(hvac.ElectricalKw > 0);
        Assert.True(Math.Sign(hvac.ThermalKw) == Math.Sign(required));

        const float InitialIndoor = 22;
        const float InternalGain = 0.5f;
        const double Hours = 0.5;
        double resistance = archetype.ResistanceCPerKw;
        double capacity = archetype.CapacityKwhPerC;
        float heat = hvac.ThermalKw + InternalGain;
        float end = ThermalModel.Step(InitialIndoor, outdoor, heat, (float)resistance, (float)capacity, Hours * 3600);

        // Integrate the conduction flux analytically along the exponential trajectory.
        double steady = outdoor + (resistance * heat);
        double factor = Math.Exp(-Hours / (resistance * capacity));
        double envelopeKwh = ((outdoor - steady) * Hours / resistance)
            - ((InitialIndoor - steady) * capacity * (1 - factor));
        double storedKwh = (end - InitialIndoor) * capacity;
        Assert.InRange(Math.Abs(storedKwh - ((heat * Hours) + envelopeKwh)), 0, 1e-5);
    }
}
