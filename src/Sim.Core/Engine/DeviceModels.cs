using Sim.Core.Cities;
using Sim.Core.Devices;

namespace Sim.Core.Engine;

/// <summary>
/// Every device's model parameters, indexed <c>[table][row]</c> like the city's device tables. A table of
/// another kind has no rows.
/// <para>
/// <b>Built once because the specs are immutable and rebuilding them per step allocated.</b>
/// <c>BatterySpec</c> and friends are records - reference types - so every <c>with</c> expression in
/// <see cref="DeviceSpecs"/> is a heap allocation, and 1.2 requires steps that allocate nothing.
/// </para>
/// </summary>
internal sealed class DeviceModels
{
    internal DeviceModels(City city, ulong seed)
    {
        Batteries = Build(city, DeviceKind.Battery, DeviceSpecs.Battery);
        EvChargers = Build(city, DeviceKind.EvCharger, DeviceSpecs.EvCharger);
        SolarArrays = Build(city, DeviceKind.SolarPv, DeviceSpecs.SolarPv);
        WaterHeaters = Build(city, DeviceKind.WaterHeater,
            (table, row) => DeviceSpecs.WaterHeater(table, row, seed, city.HomeIds[table.HomeIndices[row]]));
    }

    internal BatterySpec[][] Batteries { get; }

    internal EvChargerSpec[][] EvChargers { get; }

    internal SolarPvSpec[][] SolarArrays { get; }

    internal WaterHeaterSpec[][] WaterHeaters { get; }

    private static TSpec[][] Build<TSpec>(City city, DeviceKind kind, Func<DeviceTable, int, TSpec> create)
    {
        TSpec[][] tables = new TSpec[city.Devices.Count][];
        for (int t = 0; t < tables.Length; t++)
        {
            DeviceTable table = city.Devices[t];
            TSpec[] specs = table.Kind == kind ? new TSpec[table.Count] : [];
            for (int row = 0; row < specs.Length; row++)
            {
                specs[row] = create(table, row);
            }

            tables[t] = specs;
        }

        return tables;
    }
}
