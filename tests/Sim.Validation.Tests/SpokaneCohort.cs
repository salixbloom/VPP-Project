using System.Globalization;
using Sim.Core.Cities;
using Sim.Core.Random;
using Sim.Core.Thermal;

namespace Sim.Validation.Tests;

internal readonly record struct SampledHome(int Index, double Weight);

internal sealed record SpokaneCohort(City City, double[] Weights)
{
    private const int CohortSize = 32;
    private const ulong SamplingSeed = 930;

    internal static SpokaneCohort[] Sample(City city, string records, int sampleCount)
    {
        uint[] ids = city.HomeIds.ToArray();
        List<RegionRange> tracts = ReadTracts(records, ids);
        if (sampleCount < tracts.Count || sampleCount > ids.Length)
        {
            throw new ArgumentException("Choose a sample with at least one home per tract and no more than the city count.", nameof(sampleCount));
        }

        // Give every tract a home. Allocate the remaining positions proportionally to the
        // remaining stock, then use a stable seeded draw without replacement inside each tract.
        List<SampledHome> homes = new(sampleCount);
        int assigned = 0;
        foreach (RegionRange tract in tracts)
        {
            int remaining = sampleCount - tracts.Count;
            int available = ids.Length - tracts.Count;
            int quotaStart = available == 0 ? 0 : (int)((long)remaining * (tract.Start - assigned) / available);
            int quotaEnd = available == 0 ? 0 : (int)((long)remaining * (tract.End - assigned - 1) / available);
            int count = 1 + quotaEnd - quotaStart;
            double weight = (double)tract.Count / count;
            homes.AddRange(Enumerable.Range(tract.Start, tract.Count)
                .OrderBy(index => Philox4x32.Bijection(ids[index], 0, 0, 0, (uint)SamplingSeed, 0))
                .Take(count)
                .Order()
                .Select(index => new SampledHome(index, weight)));
            assigned++;
        }

        return homes.Chunk(CohortSize).Select(sample => Project(city, sample)).ToArray();
    }

    private static List<RegionRange> ReadTracts(string path, ReadOnlySpan<uint> ids)
    {
        using StreamReader source = File.OpenText(path);
        if (source.ReadLine() is not { } header || !header.StartsWith("home_id,tract_geoid,", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Spokane household records have an unexpected header.");
        }

        List<RegionRange> tracts = [];
        HashSet<ulong> seen = [];
        ulong previous = 0;
        int start = 0;
        int index = 0;
        while (source.ReadLine() is { } line)
        {
            ReadOnlySpan<char> row = line.AsSpan();
            int first = row.IndexOf(',');
            int second = first < 0 ? -1 : row[(first + 1)..].IndexOf(',');
            if (first < 0 || second < 0 || index >= ids.Length
                || !uint.TryParse(row[..first], NumberStyles.None, CultureInfo.InvariantCulture, out uint id)
                || ids[index] != id
                || !ulong.TryParse(row.Slice(first + 1, second), NumberStyles.None, CultureInfo.InvariantCulture, out ulong tract)
                || tract == 0)
            {
                throw new InvalidDataException($"Spokane household row {index + 2} does not match the city.");
            }

            if (tract != previous)
            {
                if (!seen.Add(tract))
                {
                    throw new InvalidDataException($"Spokane tract {tract} appears in separated household ranges.");
                }

                if (index > start)
                {
                    tracts.Add(new RegionRange(start, index - start));
                }

                previous = tract;
                start = index;
            }

            index++;
        }

        if (index == 0 || index != ids.Length)
        {
            throw new InvalidDataException("Spokane household count differs from the city.");
        }

        tracts.Add(new RegionRange(start, index - start));
        return tracts;
    }

    private static SpokaneCohort Project(City original, SampledHome[] sample)
    {
        // Homes have independent physics without dispatch. A cohort can therefore share one test
        // transformer and circuit while retaining each original home ID, archetype and device.
        int size = sample.Length;
        int[] destination = new int[original.HomeCount];
        Array.Fill(destination, -1);
        uint[] ids = new uint[size];
        int[] archetypes = new int[size];
        int[] schedules = new int[size];
        double[] weights = new double[size];
        int[] homeThermostat = new int[size];
        List<HourlyThermostat> thermostats = [];
        Dictionary<int, int> thermostatIndices = [];
        for (int index = 0; index < size; index++)
        {
            SampledHome home = sample[index];
            destination[home.Index] = index;
            ids[index] = original.HomeIds[home.Index];
            archetypes[index] = original.HomeArchetypeIndex[home.Index];
            schedules[index] = original.HomeScheduleIndex[home.Index];
            weights[index] = home.Weight;
            int originalThermostat = original.HomeThermostatIndex[home.Index];
            if (!thermostatIndices.TryGetValue(originalThermostat, out int thermostat))
            {
                thermostat = thermostats.Count;
                thermostatIndices.Add(originalThermostat, thermostat);
                thermostats.Add(original.Thermostats[originalThermostat]);
            }

            homeThermostat[index] = thermostat;
        }

        List<DeviceTable> devices = [];
        foreach (DeviceTable table in original.Devices)
        {
            List<uint> deviceIds = [];
            List<int> homes = [];
            List<float> charge = [];
            List<float> discharge = [];
            List<double> capacity = [];
            List<bool> enrolled = [];
            for (int index = 0; index < table.Count; index++)
            {
                int target = destination[table.HomeIndices[index]];
                if (target >= 0)
                {
                    deviceIds.Add(table.DeviceIds[index]);
                    homes.Add(target);
                    charge.Add(table.MaxChargeKw[index]);
                    discharge.Add(table.MaxDischargeKw[index]);
                    capacity.Add(table.CapacityKwh[index]);
                    enrolled.Add(table.Enrolled[index]);
                }
            }

            if (homes.Count > 0)
            {
                devices.Add(new DeviceTable(table.Kind, [.. deviceIds], [.. homes], [.. charge],
                    [.. discharge], [.. capacity], [.. enrolled]));
            }
        }

        City city = new(ids, new int[size], new int[size], [0], [0], [new(0, size)],
            [new(0, size)], devices, 1, archetypes, schedules, [.. thermostats], homeThermostat);
        return new SpokaneCohort(city, weights);
    }
}
