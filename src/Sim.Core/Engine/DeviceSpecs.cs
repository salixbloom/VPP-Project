using Sim.Core.Cities;
using Sim.Core.Devices;

namespace Sim.Core.Engine;

/// <summary>
/// Builds a device model's parameter record from the nameplate columns a <see cref="DeviceTable"/>
/// carries.
/// <para>
/// This exists because the city file stores four generic numbers per device - max charge, max
/// discharge, capacity, enrolled - while each model in <c>Sim.Core.Devices</c> wants its own
/// specific record. Something has to map between them, and doing it in one documented place beats
/// doing it inline at every call site where the assumptions would go unstated and diverge.
/// </para>
/// <para>
/// <b>Every mapping below is an assumption, and the gaps are real.</b> Efficiencies, COP curves,
/// reserve floors and tank sizes are not in the city file, so they come from the model defaults.
/// That means two batteries of different capacity still share a round-trip efficiency. Putting
/// those columns in the file is a format change that belongs with whichever item first needs the
/// variation - 1.13 is the likeliest, since it is what compares against real data.
/// </para>
/// </summary>
internal static class DeviceSpecs
{
    /// <summary>
    /// A battery's parameters from its nameplate row.
    /// </summary>
    /// <param name="table">The device table.</param>
    /// <param name="index">Row within the table.</param>
    /// <returns>A spec for <see cref="Battery"/>.</returns>
    internal static BatterySpec Battery(DeviceTable table, int index) =>
        BatterySpec.Typical with
        {
            CapacityKwh = table.CapacityKwh[index],
            MaxChargeKw = table.MaxChargeKw[index],
            MaxDischargeKw = table.MaxDischargeKw[index],
        };

    /// <summary>Maps the charger rating and selects the efficiency for its charging level.</summary>
    /// <param name="table">The device table.</param>
    /// <param name="index">Row within the table.</param>
    /// <returns>A spec for the EV charger.</returns>
    internal static EvChargerSpec EvCharger(DeviceTable table, int index)
    {
        float rating = table.MaxChargeKw[index];
        EvChargerSpec level = rating <= EvChargerSpec.Level1.MaxPowerKw
            ? EvChargerSpec.Level1
            : EvChargerSpec.Level2;
        return level with { MaxPowerKw = rating };
    }

    /// <summary>
    /// A PV array's parameters from its nameplate row.
    /// <para>
    /// The file stores one export limit, which is taken as the <b>inverter</b> rating because that
    /// is what actually bounds export. DC capacity is then derived at the conventional 1.17 DC/AC
    /// ratio rather than invented separately - an array sized exactly to its inverter would never
    /// clip, and clipping is one of the behaviours 1.4 was asked to model.
    /// </para>
    /// </summary>
    /// <param name="table">The device table.</param>
    /// <param name="index">Row within the table.</param>
    /// <returns>A spec for <see cref="SolarPv"/>.</returns>
    internal static SolarPvSpec SolarPv(DeviceTable table, int index)
    {
        float inverterKw = table.MaxDischargeKw[index];

        return SolarPvSpec.Typical with
        {
            InverterAcRatingKw = inverterKw <= 0.0f ? 1.0f : inverterKw,
            DcCapacityKw = Math.Max(0.0f, inverterKw * 1.17f),
        };
    }

    /// <summary>
    /// A water heater's parameters from its nameplate row.
    /// <para>
    /// Draw limit decides the kind: a small element is a heat-pump unit, a large one resistance.
    /// Crude, and deliberately so - the file has no column saying which, and inferring from the
    /// element size is at least a real physical correlation rather than a coin toss.
    /// </para>
    /// </summary>
    /// <param name="table">The device table.</param>
    /// <param name="index">Row within the table.</param>
    /// <returns>A spec for <see cref="WaterHeater"/>.</returns>
    internal static WaterHeaterSpec WaterHeater(DeviceTable table, int index)
    {
        float elementKw = table.MaxChargeKw[index];

        if (elementKw <= 0.0f)
        {
            return WaterHeaterSpec.Resistance;
        }

        return elementKw < 2.5f
            ? WaterHeaterSpec.HeatPump with { ElementKw = elementKw }
            : WaterHeaterSpec.Resistance with { ElementKw = elementKw };
    }
}
