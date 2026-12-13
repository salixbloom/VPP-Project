using System.Globalization;
using System.Security.Cryptography;
using Sim.Core.Cities;
using Sim.Core.Engine;

namespace Sim.CityBuilder;

internal static class SpokanePackage
{
    private const string CityName = "spokane.city";
    private const string HomesName = "homes.csv";
    private const string GridName = "grid.csv";
    private static readonly string[] Filenames = [CityName, HomesName, GridName];

    internal static SpokaneCity Build(string inputPath, string outputPath, CityParameters parameters, bool verify)
    {
        SpokaneInputs inputs = SpokaneInputs.Load(inputPath);
        SpokaneCity spokane = SpokaneCity.Build(inputs, parameters);
        string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputPath));
        string parent = Path.GetDirectoryName(output)
            ?? throw new ArgumentException("Choose an output directory below the filesystem root.", nameof(outputPath));
        if (verify && !Directory.Exists(output))
        {
            throw new DirectoryNotFoundException($"No Spokane package at '{output}'.");
        }

        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, $".spokane-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            string file = Path.Combine(staging, CityName);
            CityFile.WriteFile(file, spokane.City);
            Validate(inputs, spokane, CityFile.ReadFile(file));
            WriteHomes(Path.Combine(staging, HomesName), spokane);
            WriteGrid(Path.Combine(staging, GridName), spokane.Grid);

            if (!verify && !Directory.Exists(output))
            {
                try
                {
                    Directory.Move(staging, output);
                    return spokane;
                }
                catch (IOException) when (Directory.Exists(output))
                {
                    // A concurrent build won publication. Compare it before reporting success.
                }
            }

            foreach (string name in Filenames)
            {
                byte[] expected = Hash(Path.Combine(staging, name));
                byte[] actual = Hash(Path.Combine(output, name));
                if (!expected.AsSpan().SequenceEqual(actual))
                {
                    throw new IOException($"'{Path.Combine(output, name)}' differs from the generated package. Choose a new output directory to build another version.");
                }
            }

            if (verify)
            {
                City saved = CityFile.ReadFile(Path.Combine(output, CityName));
                Validate(inputs, spokane, saved);
                SimState state = new(saved) { OutdoorC = -15.0f };
                new ReferenceEngine(state, seed: parameters.Seed).Step();
                foreach (double load in state.SubstationNetKw)
                {
                    if (!double.IsFinite(load))
                    {
                        throw new InvalidDataException("The generated city produced a nonfinite substation load.");
                    }
                }
            }

            return spokane;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                foreach (string name in Filenames)
                {
                    File.Delete(Path.Combine(staging, name));
                }

                Directory.Delete(staging);
            }
        }
    }

    internal static void Validate(SpokaneInputs inputs, SpokaneCity spokane, City loaded)
    {
        if (loaded.HomeCount != spokane.Homes.Length
            || loaded.TransformerCount != spokane.Grid.Transformers.Length
            || loaded.CircuitCount != spokane.Grid.Circuits.Length
            || loaded.SubstationCount != spokane.Grid.Substations.Length
            || !loaded.HomeArchetypeIndex.SequenceEqual(spokane.City.HomeArchetypeIndex)
            || !loaded.HomeScheduleIndex.SequenceEqual(spokane.City.HomeScheduleIndex)
            || !loaded.HomeThermostatIndex.SequenceEqual(spokane.City.HomeThermostatIndex)
            || loaded.Thermostats.Length != spokane.City.Thermostats.Length)
        {
            throw new InvalidDataException("The binary city does not match its Spokane household and topology records.");
        }

        for (int index = 0; index < loaded.Thermostats.Length; index++)
        {
            if (!loaded.Thermostats[index].Weekday.SequenceEqual(spokane.City.Thermostats[index].Weekday)
                || !loaded.Thermostats[index].Weekend.SequenceEqual(spokane.City.Thermostats[index].Weekend))
            {
                throw new InvalidDataException($"The binary thermostat profile {index} differs from the assigned donor.");
            }
        }

        int ordinal = 0;
        foreach (SpokaneTract tract in inputs.Tracts)
        {
            int[][] counts = tract.Margins.Select(margin => new int[margin.Length]).ToArray();
            HashSet<uint> allowedPumas = tract.Pumas.Select(puma => puma.Id).ToHashSet();
            for (int n = 0; n < tract.Count; n++, ordinal++)
            {
                SpokaneHome home = spokane.Homes[ordinal];
                if (home.Tract != tract.Geoid || loaded.HomeIds[ordinal] != (uint)(ordinal + 1)
                    || !allowedPumas.Contains(home.Donor.Puma)
                    || loaded.HomeCircuitIndex[ordinal] != loaded.TransformerCircuitIndex[loaded.HomeTransformerIndex[ordinal]])
                {
                    throw new InvalidDataException($"Unexpected household, PUMA, or grid parent in tract {tract.Geoid}.");
                }

                counts[SpokaneHousing.Structure][home.Categories.Structure]++;
                counts[SpokaneHousing.Vintage][home.Categories.Vintage]++;
                counts[SpokaneHousing.Fuel][home.Categories.Fuel]++;
                counts[SpokaneHousing.Tenure][home.Categories.Tenure]++;
            }

            for (int dimension = 0; dimension < counts.Length; dimension++)
            {
                if (!counts[dimension].AsSpan().SequenceEqual(tract.Margins[dimension]))
                {
                    throw new InvalidDataException($"ACS margin {tract.Geoid}/{SpokaneHousing.Dimensions[dimension]} differs.");
                }
            }
        }

        if (ordinal != loaded.HomeCount)
        {
            throw new InvalidDataException("Some city homes are missing from the ACS tracts.");
        }

        double[] transformers = CheckLoads(spokane.HomePeaks, loaded.HomeTransformerIndex, spokane.Grid.Transformers);
        double[] circuits = CheckLoads(transformers, loaded.TransformerCircuitIndex, spokane.Grid.Circuits);
        _ = CheckLoads(circuits, loaded.CircuitSubstationIndex, spokane.Grid.Substations);
    }

    private static double[] CheckLoads(ReadOnlySpan<double> children, ReadOnlySpan<int> parents, RatedRange[] rated)
    {
        double[] loads = new double[rated.Length];
        int[] counts = new int[rated.Length];
        for (int child = 0; child < children.Length; child++)
        {
            int parent = parents[child];
            RegionRange range = rated[parent].Children;
            if (child < range.Start || child >= range.End)
            {
                throw new InvalidDataException("A city row is outside its parent's rated child range.");
            }

            loads[parent] += children[child];
            counts[parent]++;
        }

        for (int node = 0; node < rated.Length; node++)
        {
            RatedRange rating = rated[node];
            if (counts[node] == 0 || counts[node] != rating.Children.Count
                || loads[node] != rating.DesignKw
                || loads[node] > rating.RatingKw * SpokaneGrid.PlanningFraction)
            {
                throw new InvalidDataException($"Grid row {node + 1} violates the design capacity or topology.");
            }
        }

        return loads;
    }

    private static byte[] Hash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private static void WriteHomes(string path, SpokaneCity spokane)
    {
        using StreamWriter writer = new(path) { NewLine = "\n" };
        writer.WriteLine("home_id,tract_geoid,building_id,puma_geoid_2010,structure,vintage,heating_fuel,tenure,structure_proxy,vintage_proxy,fuel_proxy,tenure_proxy,archetype_index,design_kw");
        string[][] labels = SpokaneHousing.Categories;
        for (int home = 0; home < spokane.Homes.Length; home++)
        {
            SpokaneHome row = spokane.Homes[home];
            HousingProfile categories = row.Categories;
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{home + 1},{row.Tract},{row.Donor.BuildingId},{row.Donor.Puma},{labels[0][categories.Structure]},{labels[1][categories.Vintage]},{labels[2][categories.Fuel]},{labels[3][categories.Tenure]},{Flag(row.StructureProxy)},{Flag(row.VintageProxy)},{Flag(row.FuelProxy)},{Flag(row.TenureProxy)},{spokane.City.HomeArchetypeIndex[home]},{spokane.HomePeaks[home]:R}"));
        }
    }

    private static int Flag(bool value) => value ? 1 : 0;

    private static void WriteGrid(string path, SpokaneGrid grid)
    {
        using StreamWriter writer = new(path) { NewLine = "\n" };
        writer.WriteLine("level,id,parent_id,first_child_id,child_count,design_kw,rating_kw");
        WriteGridRows(writer, "transformer", grid.Transformers, SpokaneGrid.Parents(grid.Circuits, grid.Transformers.Length));
        WriteGridRows(writer, "circuit", grid.Circuits, SpokaneGrid.Parents(grid.Substations, grid.Circuits.Length));
        WriteGridRows(writer, "substation", grid.Substations, null);
    }

    private static void WriteGridRows(StreamWriter writer, string level, RatedRange[] nodes, int[]? parents)
    {
        for (int node = 0; node < nodes.Length; node++)
        {
            RatedRange row = nodes[node];
            int parent = parents is null ? 0 : parents[node] + 1;
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{level},{node + 1},{parent},{row.Children.Start + 1},{row.Children.Count},{row.DesignKw:R},{row.RatingKw}"));
        }
    }
}
