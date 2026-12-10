using Sim.Core.Cities;

namespace Sim.Core.Engine;

/// <summary>
/// How the home array is divided between workers (<c>PLAN.md</c> 1.2: "<c>Parallel.For</c> over
/// regions; each region writes only its own ranges").
/// <para>
/// Decision 0006 makes the circuit the unit of parallelism, and <see cref="PerCircuit"/> is the
/// default. But <c>PLAN.md</c> 1.2 also requires a metamorphic test that "splitting a circuit into
/// two regions doesn't change any home's trajectory or the combined totals", so the partition has to
/// be a separate concept from the circuit rather than identical to it. That test is the whole reason
/// this type exists: if the partition were hard-wired to circuits there would be nothing to vary,
/// and the property would be untestable rather than true.
/// </para>
/// <para>
/// <b>Boundaries must align with transformers.</b> Every region owns whole transformers, because the
/// parallel phase writes per-transformer sums: a boundary falling mid-transformer would have two
/// workers writing the same accumulator, which is a data race and would make results depend on
/// timing. Circuit and substation totals are deliberately <i>not</i> computed in parallel - they are
/// rolled up afterwards in index order, which is what makes the result identical at any thread count
/// and under any partition.
/// </para>
/// </summary>
public sealed class RegionPartition
{
    private readonly RegionRange[] _homeRanges;
    private readonly RegionRange[] _transformerRanges;

    private RegionPartition(RegionRange[] homeRanges, RegionRange[] transformerRanges)
    {
        _homeRanges = homeRanges;
        _transformerRanges = transformerRanges;
    }

    /// <summary>Number of regions, which is the parallel width.</summary>
    public int RegionCount => _homeRanges.Length;

    /// <summary>Home range owned by each region.</summary>
    public ReadOnlySpan<RegionRange> HomeRanges => _homeRanges;

    /// <summary>Transformer range owned by each region.</summary>
    public ReadOnlySpan<RegionRange> TransformerRanges => _transformerRanges;

    /// <summary>
    /// One region per circuit - the default, and what decision 0006 intends.
    /// </summary>
    /// <param name="city">The city to partition.</param>
    public static RegionPartition PerCircuit(City city)
    {
        ArgumentNullException.ThrowIfNull(city);

        RegionRange[] homeRanges = new RegionRange[city.CircuitCount];
        RegionRange[] transformerRanges = new RegionRange[city.CircuitCount];

        for (int circuit = 0; circuit < city.CircuitCount; circuit++)
        {
            homeRanges[circuit] = city.CircuitRanges[circuit];
            transformerRanges[circuit] = TransformersOfCircuit(city, circuit);
        }

        return new RegionPartition(homeRanges, transformerRanges);
    }

    /// <summary>
    /// Splits every circuit into <paramref name="piecesPerCircuit"/> regions, used by 1.2's
    /// metamorphic test. Each piece gets whole transformers; a circuit with fewer transformers than
    /// requested pieces simply yields fewer, rather than producing empty or straddling regions.
    /// </summary>
    /// <param name="city">The city to partition.</param>
    /// <param name="piecesPerCircuit">How many regions to make from each circuit.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="piecesPerCircuit"/> is not positive.</exception>
    public static RegionPartition SplitCircuits(City city, int piecesPerCircuit)
    {
        ArgumentNullException.ThrowIfNull(city);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(piecesPerCircuit);

        List<RegionRange> homeRanges = [];
        List<RegionRange> transformerRanges = [];

        for (int circuit = 0; circuit < city.CircuitCount; circuit++)
        {
            RegionRange transformers = TransformersOfCircuit(city, circuit);

            // Never more pieces than transformers: a region with no transformers owns no homes and
            // would only add scheduling overhead, and one that straddled a transformer would race.
            int pieces = Math.Min(piecesPerCircuit, Math.Max(transformers.Count, 1));

            for (int piece = 0; piece < pieces; piece++)
            {
                int transformerStart = transformers.Start + (transformers.Count * piece / pieces);
                int transformerEnd = transformers.Start + (transformers.Count * (piece + 1) / pieces);
                int transformerCount = transformerEnd - transformerStart;

                if (transformerCount <= 0)
                {
                    continue;
                }

                // The home range is the union of this piece's transformers' ranges. Because homes
                // are sorted by circuit then transformer (decision 0006), that union is itself
                // contiguous - which is the property that makes a region a range at all.
                int homeStart = city.TransformerRanges[transformerStart].Start;
                int homeEnd = city.TransformerRanges[transformerEnd - 1].End;

                homeRanges.Add(new RegionRange(homeStart, homeEnd - homeStart));
                transformerRanges.Add(new RegionRange(transformerStart, transformerCount));
            }
        }

        return new RegionPartition([.. homeRanges], [.. transformerRanges]);
    }

    /// <summary>
    /// Throws unless the partition tiles the city exactly: every home and every transformer in
    /// exactly one region, contiguous and non-overlapping.
    /// <para>
    /// Checked rather than trusted because the whole lock-free design rests on it. A gap would mean
    /// homes silently never stepped; an overlap would mean two workers writing the same slot, which
    /// shows up as results that change with thread count rather than as a crash.
    /// </para>
    /// </summary>
    /// <param name="city">The city this partition is for.</param>
    /// <exception cref="ArgumentException">The partition does not tile the city.</exception>
    public void Validate(City city)
    {
        ArgumentNullException.ThrowIfNull(city);

        int expectedHome = 0;
        int expectedTransformer = 0;

        for (int region = 0; region < RegionCount; region++)
        {
            RegionRange homes = _homeRanges[region];
            RegionRange transformers = _transformerRanges[region];

            if (homes.Start != expectedHome)
            {
                throw new ArgumentException(
                    $"Region {region} starts at home {homes.Start} but the previous region ended " +
                    $"at {expectedHome}: regions must be contiguous and must not overlap.",
                    nameof(city));
            }

            if (transformers.Start != expectedTransformer)
            {
                throw new ArgumentException(
                    $"Region {region} starts at transformer {transformers.Start} but the previous " +
                    $"region ended at {expectedTransformer}.",
                    nameof(city));
            }

            // Bounds BEFORE dereferencing. Without this, a partition built for a larger city - the
            // realistic mismatch, a city regenerated at a different size while a partition is
            // reused - indexed past the end below and threw IndexOutOfRangeException, which tells
            // the reader nothing about what actually disagreed. Found by testing this method's
            // failure paths, which nothing had exercised because the engine only ever builds valid
            // partitions.
            if (homes.End > city.HomeCount || transformers.End > city.TransformerCount)
            {
                throw new ArgumentException(
                    $"Region {region} covers homes [{homes.Start}, {homes.End}) and transformers " +
                    $"[{transformers.Start}, {transformers.End}), but this city has " +
                    $"{city.HomeCount} homes and {city.TransformerCount} transformers. The " +
                    "partition was built for a different city.",
                    nameof(city));
            }

            // The transformers a region owns must account for exactly the homes it owns, or a
            // transformer total would include homes another region is responsible for.
            int homesFromTransformers = 0;
            for (int t = transformers.Start; t < transformers.End; t++)
            {
                homesFromTransformers += city.TransformerRanges[t].Count;
            }

            if (homesFromTransformers != homes.Count)
            {
                throw new ArgumentException(
                    $"Region {region} owns {homes.Count} homes but its {transformers.Count} " +
                    $"transformers account for {homesFromTransformers}: region boundaries must " +
                    "align with transformer boundaries.",
                    nameof(city));
            }

            expectedHome = homes.End;
            expectedTransformer = transformers.End;
        }

        if (expectedHome != city.HomeCount)
        {
            throw new ArgumentException(
                $"The partition covers {expectedHome} homes but the city has {city.HomeCount}.",
                nameof(city));
        }

        if (expectedTransformer != city.TransformerCount)
        {
            throw new ArgumentException(
                $"The partition covers {expectedTransformer} transformers but the city has " +
                $"{city.TransformerCount}.",
                nameof(city));
        }
    }

    private static RegionRange TransformersOfCircuit(City city, int circuit)
    {
        // Transformers are numbered circuit by circuit, so a circuit's transformers are a
        // contiguous run. Found by scanning rather than assumed from a formula, because the city
        // builder's transformers-per-circuit is not the only possible layout - TestCityBuilder
        // produces uneven ones.
        int start = -1;
        int count = 0;

        for (int t = 0; t < city.TransformerCount; t++)
        {
            if (city.TransformerCircuitIndex[t] != circuit)
            {
                continue;
            }

            if (start < 0)
            {
                start = t;
            }

            count++;
        }

        return new RegionRange(start < 0 ? 0 : start, count);
    }
}
