using System.Globalization;
using Sim.Core.Thermal;

namespace Sim.CityBuilder;

internal sealed record SpokaneStock(
    uint BuildingId, uint Puma, double Weight, HousingProfile Bands, bool HeatPump, double PeakKw, HourlyThermostat Thermostat);

internal readonly record struct HousingProfile(int Structure, int Vintage, int Fuel, int Tenure);

internal sealed record SpokaneTract(string Geoid, int Count, int[][] Margins, SpokanePuma[] Pumas);

internal readonly record struct SpokanePuma(uint Id, long Land, long TractLand);

internal sealed record SpokaneInputs(SpokaneTract[] Tracts, SpokaneStock[] Stock)
{
    internal const string HousingFile = "tract-housing.csv";
    internal const string PumaFile = "tract-pumas.csv";
    internal const string StockFile = "resstock-candidates.csv";

    internal const string HousingHeader = "tract_geoid,dimension,category,tract_estimate,city_estimate";
    internal const string PumaHeader = "tract_geoid,puma_geoid_2010,overlap_land,tract_land";
    internal const string StockHeader = "building_id,puma_geoid_2010,weight,structure,vintage,heating_fuel,tenure,hvac,peak_kw,weekday_thermostat_c,weekend_thermostat_c";

    internal static SpokaneInputs Load(string directory)
    {
        Dictionary<string, Dictionary<(string Dimension, string Category), int>> housing =
            new(StringComparer.Ordinal);
        foreach (string[] row in Rows(Path.Combine(directory, HousingFile), HousingHeader))
        {
            RequireGeoid(row[0], 11);
            int full = ParseCount(row[3]);
            int count = ParseCount(row[4]);
            if (!housing.TryGetValue(row[0], out Dictionary<(string, string), int>? cells))
            {
                cells = new();
                housing.Add(row[0], cells);
            }

            if (count > full || !cells.TryAdd((row[1], row[2]), count))
            {
                throw new FormatException($"Invalid or duplicate ACS estimate for {row[0]}/{row[1]}/{row[2]}.");
            }
        }

        ILookup<string, SpokanePuma> pumas = Rows(Path.Combine(directory, PumaFile), PumaHeader)
            .ToLookup(row => row[0], ParsePuma, StringComparer.Ordinal);

        SpokaneStock[] stock = Rows(Path.Combine(directory, StockFile), StockHeader)
            .Select(ParseStock)
            .OrderBy(row => row.BuildingId)
            .ToArray();
        HashSet<uint> stockPumas = stock.Select(row => row.Puma).ToHashSet();
        if (stock.Length == 0 || stock.Select(row => row.BuildingId).Distinct().Count() != stock.Length)
        {
            throw new FormatException("ResStock requires nonempty, unique building IDs.");
        }

        if (housing.Count == 0 || pumas.Any(group => !housing.ContainsKey(group.Key)))
        {
            throw new FormatException("The housing and PUMA files must cover the same nonempty set of tracts.");
        }

        SpokaneTract[] tracts = housing.Keys.Order(StringComparer.Ordinal).Select(geoid =>
        {
            Dictionary<(string, string), int> cells = housing[geoid];
            if (!cells.Remove(("households", "all"), out int count))
            {
                throw new FormatException($"Missing ACS household total for {geoid}.");
            }

            int[][] margins = new int[SpokaneHousing.Dimensions.Length][];
            for (int dimension = 0; dimension < margins.Length; dimension++)
            {
                string name = SpokaneHousing.Dimensions[dimension];
                string[] categories = SpokaneHousing.Categories[dimension];
                int[] counts = new int[categories.Length];
                for (int label = 0; label < counts.Length; label++)
                {
                    if (!cells.Remove((name, categories[label]), out counts[label]))
                    {
                        throw new FormatException($"Missing ACS estimate for {geoid}/{name}/{categories[label]}.");
                    }
                }

                if (counts.Sum() != count)
                {
                    throw new FormatException($"ACS margin {geoid}/{name} does not add up to {count}.");
                }

                margins[dimension] = counts;
            }

            SpokanePuma[] overlaps = pumas[geoid].OrderBy(row => row.Id).ToArray();
            if (cells.Count != 0 || overlaps.Length == 0
                || overlaps.Select(row => row.Id).Distinct().Count() != overlaps.Length
                || overlaps.Any(row => row.TractLand != overlaps[0].TractLand || !stockPumas.Contains(row.Id))
                || overlaps.Sum(row => row.Land) != overlaps[0].TractLand)
            {
                throw new FormatException($"Unexpected ACS categories or incomplete PUMA coverage for {geoid}.");
            }

            return new SpokaneTract(geoid, count, margins, overlaps);
        }).ToArray();

        if (tracts.All(tract => tract.Count == 0))
        {
            throw new FormatException("The Spokane input contains zero occupied households.");
        }

        return new SpokaneInputs(tracts, stock);
    }

    private static SpokaneStock ParseStock(string[] row)
    {
        uint id = uint.Parse(row[0], NumberStyles.None, CultureInfo.InvariantCulture);
        double weight = ParseNumber(row[2]);
        double peak = ParseNumber(row[8]);
        if (id == 0 || weight <= 0 || peak < 0)
        {
            throw new FormatException($"Invalid weight or electric peak for ResStock building {row[0]}.");
        }

        return new SpokaneStock(id, ParsePumaId(row[1]), weight, SpokaneHousing.StockBands(row),
            row[7] switch
            {
                "heat-pump" => true,
                "other" => false,
                _ => throw new FormatException($"Invalid HVAC classification for ResStock building {row[0]}."),
            }, peak, new HourlyThermostat(ParseSetpoints(row[9]), ParseSetpoints(row[10])));
    }

    private static float[] ParseSetpoints(string cell) =>
        cell.Split('|').Select(value => (float)ParseNumber(value)).ToArray();

    private static SpokanePuma ParsePuma(string[] row)
    {
        long land = long.Parse(row[2], NumberStyles.None, CultureInfo.InvariantCulture);
        long tractLand = long.Parse(row[3], NumberStyles.None, CultureInfo.InvariantCulture);
        if (land <= 0 || land > tractLand)
        {
            throw new FormatException($"Invalid 2010 PUMA land overlap for {row[0]}.");
        }

        return new SpokanePuma(ParsePumaId(row[1]), land, tractLand);
    }

    private static uint ParsePumaId(string text)
    {
        RequireGeoid(text, 7);
        return uint.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static void RequireGeoid(string text, int length)
    {
        if (text.Length != length || !text.StartsWith("53", StringComparison.Ordinal) || !text.All(char.IsAsciiDigit))
        {
            throw new FormatException($"Invalid Washington GEOID '{text}'.");
        }
    }

    private static int ParseCount(string value) =>
        int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);

    private static double ParseNumber(string value)
    {
        double number = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(number) ? number : throw new FormatException($"Expected a finite number, got '{value}'.");
    }

    private static IEnumerable<string[]> Rows(string path, string header)
    {
        using StreamReader reader = File.OpenText(path);
        if (reader.ReadLine() != header)
        {
            throw new FormatException($"{Path.GetFileName(path)} has an unexpected header.");
        }

        int columns = header.Count(character => character == ',') + 1;
        int lineNumber = 1;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            string[] row = line.Split(',');
            // These files are the normalized pipeline contract. Their category tokens never need CSV quoting.
            if (row.Length != columns || line.Contains('"', StringComparison.Ordinal))
            {
                throw new FormatException($"{Path.GetFileName(path)} line {lineNumber} has invalid columns.");
            }

            yield return row;
        }
    }
}

internal static class SpokaneHousing
{
    internal const int Structure = 0;
    internal const int Vintage = 1;
    internal const int Fuel = 2;
    internal const int Tenure = 3;
    internal const int Electricity = 2;
    internal const int NoHeat = 8;

    internal static string[] Dimensions { get; } = ["structure", "vintage", "heating-fuel", "tenure"];

    internal static string[][] Categories { get; } =
    [
        ["1-detached", "1-attached", "2", "3-4", "5-9", "10-19", "20-49", "50+", "mobile-home", "other"],
        ["2020+", "2010-2019", "2000-2009", "1990-1999", "1980-1989", "1970-1979", "1960-1969", "1950-1959", "1940-1949", "pre-1940"],
        ["utility-gas", "bottled-gas", "electricity", "fuel-oil", "coal", "wood", "solar", "other", "none"],
        ["owner", "renter"],
    ];

    // Map a detailed ACS category to the comparable group used by ResStock.
    internal static int[][] Bands { get; } =
    [
        [0, 1, 2, 2, 4, 4, 4, 4, 8, 9],
        [1, 1, 2, 3, 3, 5, 5, 7, 7, 9],
        [0, 1, 2, 3, 4, 4, 4, 4, 8],
        [0, 1],
    ];

    internal static HousingProfile StockBands(string[] row) => new(
        row[3] switch
        {
            "Single-Family Detached" => 0,
            "Single-Family Attached" => 1,
            "Multi-Family with 2 - 4 Units" => 2,
            "Multi-Family with 5+ Units" => 4,
            "Mobile Home" => 8,
            _ => throw Unknown(row[3]),
        },
        row[4] switch
        {
            "2010s" => 1,
            "2000-09" => 2,
            "1980-99" => 3,
            "1960-79" => 5,
            "1940-59" => 7,
            "<1940" => 9,
            _ => throw Unknown(row[4]),
        },
        row[5] switch
        {
            "Natural Gas" => 0,
            "Propane" => 1,
            "Electricity" => 2,
            "Fuel Oil" => 3,
            "Other Fuel" => 4,
            "None" => 8,
            _ => throw Unknown(row[5]),
        },
        row[6] switch
        {
            "Owner" => 0,
            "Renter" => 1,
            "" => -1,
            _ => throw Unknown(row[6]),
        });

    private static FormatException Unknown(string value) =>
        new($"Unknown normalized ResStock category '{value}'.");
}
