using System.Globalization;
using Sim.Core.Cities;

namespace Sim.Grid;

/// <summary>Positive nameplate ratings in kW, in the city's aggregation order.</summary>
public sealed class GridRatings
{
    private const string Header = "level,id,parent_id,first_child_id,child_count,design_kw,rating_kw";

    private readonly float[] _transformers;
    private readonly float[] _circuits;
    private readonly float[] _substations;

    /// <summary>Creates ratings from the supplied sets in city order.</summary>
    /// <param name="transformers">Transformer ratings, in kW.</param>
    /// <param name="circuits">Circuit ratings, in kW.</param>
    /// <param name="substations">Substation ratings, in kW.</param>
    public GridRatings(ReadOnlySpan<float> transformers, ReadOnlySpan<float> circuits, ReadOnlySpan<float> substations)
    {
        Validate(transformers, nameof(transformers));
        Validate(circuits, nameof(circuits));
        Validate(substations, nameof(substations));
        _transformers = transformers.ToArray();
        _circuits = circuits.ToArray();
        _substations = substations.ToArray();
    }

    /// <summary>Transformer nameplate kW.</summary>
    public ReadOnlySpan<float> Transformers => _transformers;

    /// <summary>Circuit nameplate kW.</summary>
    public ReadOnlySpan<float> Circuits => _circuits;

    /// <summary>Substation nameplate kW.</summary>
    public ReadOnlySpan<float> Substations => _substations;

    /// <summary>Rates every asset at the same power per home it serves, so the whole city gets that much per home.</summary>
    /// <param name="city">The city to rate.</param>
    /// <param name="kwPerHome">Grid power available per home, kW.</param>
    public static GridRatings PerHome(City city, float kwPerHome)
    {
        ArgumentNullException.ThrowIfNull(city);
        float[] transformers = new float[city.TransformerCount];
        float[] circuits = new float[city.CircuitCount];
        float[] substations = new float[city.SubstationCount];
        for (int transformer = 0; transformer < transformers.Length; transformer++)
        {
            int homes = city.TransformerRanges[transformer].Count;
            int circuit = city.TransformerCircuitIndex[transformer];
            transformers[transformer] = homes;
            circuits[circuit] += homes;
            substations[city.CircuitSubstationIndex[circuit]] += homes;
        }

        // An asset with no homes still needs a rating; nothing will load it.
        static float[] Rate(float[] homes, float kw) => [.. homes.Select(count => Math.Max(1f, count) * kw)];
        return new GridRatings(Rate(transformers, kwPerHome), Rate(circuits, kwPerHome), Rate(substations, kwPerHome));
    }

    /// <summary>Loads the Phase 1.7 rating file and checks the IDs and topology against the city.</summary>
    /// <param name="city">The city described by the sidecar.</param>
    /// <param name="path">Path to the generated grid.csv.</param>
    /// <returns>Aligned operational ratings.</returns>
    public static GridRatings Load(City city, string path)
    {
        ArgumentNullException.ThrowIfNull(city);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using StreamReader reader = File.OpenText(path);
        if (reader.ReadLine() != Header)
        {
            throw new FormatException("The grid rating CSV has an unexpected header.");
        }

        float[] transformers = ReadLevel(reader, "transformer", city.TransformerRanges, city.TransformerCircuitIndex);
        float[] circuits = ReadLevel(reader, "circuit",
            ChildRanges(city.TransformerCircuitIndex, city.CircuitCount), city.CircuitSubstationIndex);
        float[] substations = ReadLevel(reader, "substation",
            ChildRanges(city.CircuitSubstationIndex, city.SubstationCount), default);
        if (reader.ReadLine() is not null)
        {
            throw new FormatException("The grid rating CSV contains extra rows.");
        }

        return new GridRatings(transformers, circuits, substations);
    }

    private static float[] ReadLevel(
        StreamReader reader, string level, ReadOnlySpan<RegionRange> children, ReadOnlySpan<int> parents)
    {
        float[] ratings = new float[children.Length];
        for (int index = 0; index < children.Length; index++)
        {
            int id = index + 1;
            int parentId = parents.IsEmpty ? 0 : parents[index] + 1;
            string[]? row = reader.ReadLine()?.Split(',');
            if (row is not { Length: 7 } || row[0] != level
                || !Matches(row[1], id) || !Matches(row[2], parentId)
                || !Matches(row[3], children[index].Start + 1)
                || !Matches(row[4], children[index].Count))
            {
                throw new FormatException($"Grid rating row for {level} {id} does not match the city topology.");
            }

            if (!float.TryParse(row[6], NumberStyles.Float, CultureInfo.InvariantCulture, out float rating)
                || !float.IsFinite(rating) || rating <= 0)
            {
                throw new FormatException($"Grid rating for {level} {id} must be positive and finite.");
            }

            ratings[index] = rating;
        }

        return ratings;
    }

    private static bool Matches(string field, int expected) =>
        int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number == expected;

    private static RegionRange[] ChildRanges(ReadOnlySpan<int> childParents, int parentCount)
    {
        RegionRange[] ranges = new RegionRange[parentCount];
        int start = 0;
        for (int parent = 0; parent < parentCount; parent++)
        {
            int end = start;
            while (end < childParents.Length && childParents[end] == parent)
            {
                end++;
            }

            ranges[parent] = new RegionRange(start, end - start);
            start = end;
        }

        if (start != childParents.Length)
        {
            throw new ArgumentException("The city must group each asset's children contiguously in parent order.");
        }

        return ranges;
    }

    private static void Validate(ReadOnlySpan<float> ratings, string parameter)
    {
        foreach (float rating in ratings)
        {
            if (!float.IsFinite(rating) || rating <= 0)
            {
                throw new ArgumentException("A grid rating must be positive and finite.", parameter);
            }
        }
    }
}
