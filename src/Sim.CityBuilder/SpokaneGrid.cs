using Sim.Core.Cities;

namespace Sim.CityBuilder;

internal readonly record struct RatedRange(RegionRange Children, double DesignKw, int RatingKw);

internal sealed record SpokaneGrid(RatedRange[] Transformers, RatedRange[] Circuits, RatedRange[] Substations)
{
    internal const double PlanningFraction = 0.8;
    private static readonly int[] TransformerRatings = [25, 50, 75, 100, 167];
    private static readonly int[] CircuitRatings = [3000, 5000, 7500, 10000];
    private static readonly int[] SubstationRatings = [20000, 30000, 45000, 60000];

    internal static SpokaneGrid Size(double[] homePeaks)
    {
        RatedRange[] transformers = Pack(homePeaks, TransformerRatings);
        RatedRange[] circuits = Pack(transformers.Select(node => node.DesignKw).ToArray(), CircuitRatings);
        RatedRange[] substations = Pack(circuits.Select(node => node.DesignKw).ToArray(), SubstationRatings);
        return new SpokaneGrid(transformers, circuits, substations);
    }

    internal static int[] Parents(RatedRange[] nodes, int childCount)
    {
        int[] parents = new int[childCount];
        for (int node = 0; node < nodes.Length; node++)
        {
            RegionRange range = nodes[node].Children;
            parents.AsSpan(range.Start, range.Count).Fill(node);
        }

        return parents;
    }

    private static RatedRange[] Pack(double[] childPeaks, int[] ratings)
    {
        double maximum = ratings[^1] * PlanningFraction;
        List<RatedRange> groups = [];
        int first = 0;
        double load = 0;
        for (int child = 0; child < childPeaks.Length; child++)
        {
            double peak = childPeaks[child];
            if (!double.IsFinite(peak) || peak <= 0 || peak > maximum)
            {
                throw new ArgumentException($"Design load {peak} kW is outside the available ratings.", nameof(childPeaks));
            }

            if (load + peak > maximum)
            {
                groups.Add(Rate(first, child, load, ratings));
                first = child;
                load = 0;
            }

            load += peak;
        }

        if (first < childPeaks.Length)
        {
            groups.Add(Rate(first, childPeaks.Length, load, ratings));
        }

        return groups.ToArray();
    }

    private static RatedRange Rate(int first, int end, double load, int[] ratings)
    {
        int rating = Array.Find(ratings, capacity => load <= capacity * PlanningFraction);
        return new RatedRange(new RegionRange(first, end - first), load, rating);
    }
}
