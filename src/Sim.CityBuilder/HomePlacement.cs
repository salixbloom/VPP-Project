using System.Buffers.Binary;

namespace Sim.CityBuilder;

/// <summary>
/// Homes placed on real residential parcels in Spokane, and the circuits grown around them
/// (decision 0086). Positions are parcel centers rounded to 10 m. Nothing else about a parcel is kept.
/// </summary>
/// <param name="X">Each home's distance across the map, 0 (west) to 1 (east), by home ordinal.</param>
/// <param name="Y">Each home's distance down the map, 0 (north) to 1 (south), by home ordinal.</param>
/// <param name="CircuitHomes">Homes on each circuit. Ordinals run circuit by circuit.</param>
internal sealed record HomePlacement(float[] X, float[] Y, int[] CircuitHomes)
{
    /// <summary>The square map's width and height.</summary>
    internal const float MapKm = 20f;

    private const int CellsPerKm = 100;

    // Centers the 19.6 x 19.0 km of data on the map.
    private const int EastMargin = 18;
    private const int SouthMargin = 48;

    // Every circuit's radius grows by this much, in circuit order, before any grows again.
    private const double GrowthCells = 5;
    private const int CenterRounds = 25;

    private static readonly Lazy<Cell[]> Parcels = new(ReadParcels);

    /// <summary>A place on the map in 10 m cells from its north-west corner.</summary>
    internal readonly record struct Cell(int East, int South);

    /// <summary>Residential parcels to choose from.</summary>
    internal static int ParcelCount => Parcels.Value.Length;

    /// <summary>
    /// Picks <paramref name="homeCount"/> different parcels at random, then divides them into circuits.
    /// The same arguments always give the same city.
    /// </summary>
    internal static HomePlacement Create(int homeCount, int circuitCount, int homesPerTransformer, ulong seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(circuitCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(homesPerTransformer);
        ArgumentOutOfRangeException.ThrowIfLessThan(homeCount, circuitCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(homeCount, ParcelCount);

        Cell[] homes = Choose(homeCount, seed);
        Cell[] centers = FindCenters(homes, circuitCount);
        List<int>[] circuits = Grow(homes, centers);

        float[] x = new float[homeCount];
        float[] y = new float[homeCount];
        int next = 0;
        foreach (List<int> members in circuits)
        {
            // Neighbors share a transformer, because the generator fills transformers in home order.
            int[] order = [.. members];
            Divide(homes, order, EvenSizes(order.Length, TransformersFor(order.Length, homesPerTransformer)));
            foreach (int home in order)
            {
                x[next] = (homes[home].East + EastMargin) / (MapKm * CellsPerKm);
                y[next++] = (homes[home].South + SouthMargin) / (MapKm * CellsPerKm);
            }
        }

        return new HomePlacement(x, y, [.. circuits.Select(circuit => circuit.Count)]);
    }

    /// <summary>Transformers a circuit needs so that none exceeds its limit.</summary>
    internal static int TransformersFor(int homes, int homesPerTransformer) =>
        (homes + homesPerTransformer - 1) / homesPerTransformer;

    private static Cell[] Choose(int homeCount, ulong seed)
    {
        Cell[] parcels = [.. Parcels.Value];
        for (int index = 0; index < homeCount; index++)
        {
            int pick = index + SplitMix64.NextInt(seed, (ulong)CityStream.Parcel, (ulong)index, parcels.Length - index);
            (parcels[index], parcels[pick]) = (parcels[pick], parcels[index]);
        }

        return parcels[..homeCount];
    }

    /// <summary>
    /// Finds a central home for each circuit from how the homes are spread: equal shares of the map to
    /// start with, then each center moves to the middle of the homes nearest to it. Numbered west to east.
    /// </summary>
    private static Cell[] FindCenters(Cell[] homes, int count)
    {
        int[] order = [.. Enumerable.Range(0, homes.Length)];
        int[] sizes = EvenSizes(homes.Length, count);
        Divide(homes, order, sizes);
        (double East, double South)[] centers = new (double, double)[count];
        for (int center = 0, first = 0; center < count; first += sizes[center++])
        {
            centers[center] = Middle(order.AsSpan(first, sizes[center]));
        }

        for (int round = 0; round < CenterRounds; round++)
        {
            long[] east = new long[count];
            long[] south = new long[count];
            int[] members = new int[count];
            foreach (Cell home in homes)
            {
                int nearest = 0;
                double best = double.MaxValue;
                for (int center = 0; center < count; center++)
                {
                    double distance = SquaredDistance(home, centers[center]);
                    if (distance < best)
                    {
                        best = distance;
                        nearest = center;
                    }
                }

                east[nearest] += home.East;
                south[nearest] += home.South;
                members[nearest]++;
            }

            for (int center = 0; center < count; center++)
            {
                if (members[center] > 0)
                {
                    centers[center] = ((double)east[center] / members[center], (double)south[center] / members[center]);
                }
            }
        }

        // Each circuit starts from a home of its own, so none can end up empty.
        HashSet<Cell> used = [];
        return [.. centers.Select(center =>
            {
                Cell home = homes.Where(home => !used.Contains(home))
                    .MinBy(home => (SquaredDistance(home, center), home.East, home.South));
                used.Add(home);
                return home;
            })
            .OrderBy(center => center.East).ThenBy(center => center.South)];

        (double, double) Middle(ReadOnlySpan<int> members)
        {
            long east = 0;
            long south = 0;
            foreach (int home in members)
            {
                east += homes[home].East;
                south += homes[home].South;
            }

            return ((double)east / members.Length, (double)south / members.Length);
        }
    }

    /// <summary>
    /// Grows every circuit's radius a step at a time, circuit 1 first, until each home is covered. A home
    /// joins the first circuit to reach it, so where two reach it in the same step the lower number wins.
    /// </summary>
    internal static List<int>[] Grow(Cell[] homes, Cell[] centers)
    {
        List<int>[] circuits = [.. centers.Select(_ => new List<int>())];
        for (int home = 0; home < homes.Length; home++)
        {
            // The step at which each circle reaches this home gives the same answer as growing them all.
            int first = 0;
            double earliest = double.MaxValue;
            for (int circuit = 0; circuit < centers.Length; circuit++)
            {
                double step = Math.Ceiling(Math.Sqrt(SquaredDistance(
                    homes[home], (centers[circuit].East, centers[circuit].South))) / GrowthCells);
                if (step < earliest)
                {
                    earliest = step;
                    first = circuit;
                }
            }

            circuits[first].Add(home);
        }

        return circuits;
    }

    /// <summary>Reorders homes so that consecutive groups of the given sizes are compact neighborhoods.</summary>
    private static void Divide(Cell[] homes, Span<int> order, ReadOnlySpan<int> sizes)
    {
        if (sizes.Length < 2)
        {
            return;
        }

        int west = int.MaxValue, east = int.MinValue, north = int.MaxValue, south = int.MinValue;
        foreach (int home in order)
        {
            west = Math.Min(west, homes[home].East);
            east = Math.Max(east, homes[home].East);
            north = Math.Min(north, homes[home].South);
            south = Math.Max(south, homes[home].South);
        }

        // No two homes share a cell, so this order has no ties.
        bool wide = east - west >= south - north;
        order.Sort((left, right) => wide
            ? (homes[left].East, homes[left].South).CompareTo((homes[right].East, homes[right].South))
            : (homes[left].South, homes[left].East).CompareTo((homes[right].South, homes[right].East)));

        int half = sizes.Length / 2;
        int split = 0;
        foreach (int size in sizes[..half])
        {
            split += size;
        }

        Divide(homes, order[..split], sizes[..half]);
        Divide(homes, order[split..], sizes[half..]);
    }

    private static int[] EvenSizes(int total, int parts) =>
        [.. Enumerable.Range(0, parts).Select(part => CityGenerator.DistributeEvenly(total, parts, part))];

    private static double SquaredDistance(Cell home, (double East, double South) point)
    {
        double east = home.East - point.East;
        double south = home.South - point.South;
        return (east * east) + (south * south);
    }

    private static Cell[] ReadParcels()
    {
        using Stream source = typeof(HomePlacement).Assembly.GetManifestResourceStream("spokane-homes.bin")
            ?? throw new InvalidOperationException("The Spokane parcel positions are missing from the build.");
        byte[] bytes = new byte[source.Length];
        source.ReadExactly(bytes);
        Cell[] parcels = new Cell[bytes.Length / 4];
        for (int index = 0; index < parcels.Length; index++)
        {
            ReadOnlySpan<byte> pair = bytes.AsSpan(index * 4, 4);
            parcels[index] = new Cell(BinaryPrimitives.ReadUInt16LittleEndian(pair),
                BinaryPrimitives.ReadUInt16LittleEndian(pair[2..]));
        }

        return parcels;
    }
}
