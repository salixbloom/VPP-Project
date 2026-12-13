using Sim.Core.Cities;
using Sim.Core.Devices;
using Sim.Core.Thermal;

namespace Sim.CityBuilder;

internal readonly record struct SpokaneHvac(float PeakKw, bool Enrollable);

internal sealed record SpokaneCity(City City, SpokaneHome[] Homes, double[] HomePeaks, SpokaneGrid Grid)
{
    internal static SpokaneCity Build(SpokaneInputs inputs, CityParameters parameters)
    {
        parameters.Adoption.Validate();
        SpokaneHome[] homes = SpokaneSampler.Sample(inputs, parameters.Seed);
        int[] archetypes = new int[homes.Length];
        int[] homeThermostat = new int[homes.Length];
        List<HourlyThermostat> thermostats = [];
        Dictionary<uint, int> thermostatByDonor = [];
        SpokaneHvac[] hvac = new SpokaneHvac[homes.Length];
        double[] homePeaks = new double[homes.Length];
        for (int home = 0; home < homes.Length; home++)
        {
            SpokaneHome sample = homes[home];
            int archetype = PickArchetype(sample);
            archetypes[home] = archetype;
            if (!thermostatByDonor.TryGetValue(sample.Donor.BuildingId, out int thermostat))
            {
                thermostat = thermostats.Count;
                thermostatByDonor.Add(sample.Donor.BuildingId, thermostat);
                thermostats.Add(sample.Donor.Thermostat);
            }

            homeThermostat[home] = thermostat;
            HomeArchetype template = HomeArchetype.All[archetype];
            HvacEquipment equipment = template.Equipment;
            if (sample.Categories.Fuel != SpokaneHousing.NoHeat)
            {
                hvac[home] = new SpokaneHvac(HvacPeak(equipment), equipment.HeatingKind == HeatingKind.HeatPump);
            }

            double basePeak = 0;
            for (int hour = 0; hour < 24; hour++)
            {
                double applianceKw = BaseLoad.PowerKw(
                    BaseLoadProfile.TypicalResidential, template.BaseLoadDailyKwh, hour * 3600, 1.0f);
                basePeak = Math.Max(basePeak, applianceKw);
            }

            // ResStock peaks are independent seasonal maxima. The added devices are assumed to
            // draw coincidentally at nameplate. No import-side credit is taken for PV or diversity.
            homePeaks[home] = Math.Max(sample.Donor.PeakKw, basePeak + hvac[home].PeakKw);
        }

        List<DeviceTable> devices = CityGenerator.BuildDeviceTables(parameters, homes.Length, hvac);
        foreach (DeviceTable table in devices)
        {
            if (table.Kind is DeviceKind.BaseLoad or DeviceKind.HeatPump)
            {
                continue;
            }

            for (int device = 0; device < table.Count; device++)
            {
                homePeaks[table.HomeIndices[device]] += table.MaxChargeKw[device];
            }
        }

        SpokaneGrid grid = SpokaneGrid.Size(homePeaks);
        int[] homeTransformer = SpokaneGrid.Parents(grid.Transformers, homes.Length);
        int[] transformerCircuit = SpokaneGrid.Parents(grid.Circuits, grid.Transformers.Length);
        int[] circuitSubstation = SpokaneGrid.Parents(grid.Substations, grid.Circuits.Length);
        int[] homeCircuit = Array.ConvertAll(homeTransformer, parent => transformerCircuit[parent]);
        RegionRange[] transformerRanges = grid.Transformers.Select(node => node.Children).ToArray();
        RegionRange[] circuitRanges = grid.Circuits.Select(node =>
        {
            RegionRange range = node.Children;
            int start = transformerRanges[range.Start].Start;
            return new RegionRange(start, transformerRanges[range.End - 1].End - start);
        }).ToArray();

        uint[] ids = Enumerable.Range(1, homes.Length).Select(index => (uint)index).ToArray();
        int[] schedules = CityGenerator.AssignSchedules(parameters, ids);
        City city = new(ids, homeTransformer, homeCircuit, transformerCircuit, circuitSubstation,
            circuitRanges, transformerRanges, devices, grid.Substations.Length, archetypes, schedules, [.. thermostats], homeThermostat);
        return new SpokaneCity(city, homes, homePeaks, grid);
    }

    private static int PickArchetype(SpokaneHome home)
    {
        if (home.Categories.Fuel != SpokaneHousing.Electricity)
        {
            return 0;
        }

        if (!home.Donor.HeatPump || home.FuelProxy)
        {
            return 1;
        }

        // Recent electric heat-pump homes map to the newer envelope proxy.
        return home.Categories.Vintage <= 1 ? 3 : 2;
    }

    private static float HvacPeak(HvacEquipment equipment)
    {
        // Include the cold recovery case with compressor and backup both on, just above lockout.
        float winter = equipment.Run(HvacMode.Heating, equipment.BackupCutoffC, double.MaxValue).ElectricalKw;
        float summer = equipment.Run(HvacMode.Cooling, 45.0f, -double.MaxValue).ElectricalKw;
        return Math.Max(winter, summer);
    }
}
