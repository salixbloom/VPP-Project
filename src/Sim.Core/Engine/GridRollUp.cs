using Sim.Core.Cities;

namespace Sim.Core.Engine;

/// <summary>Step 7. Sums home net loads up the grid: transformer, circuit, substation.</summary>
internal static class GridRollUp
{
    /// <summary>
    /// Step 7, first half. Each transformer total is the sum of its homes.
    /// <para>
    /// Accumulated in <see cref="double"/> per decision 0007. Summed over the transformer's own
    /// contiguous home range, in index order, so the result does not depend on the partition.
    /// </para>
    /// </summary>
    internal static void AggregateTransformers(SimState state, RegionRange transformers)
    {
        double[] transformerNetKw = state.TransformerNetKwWritable;
        ReadOnlySpan<float> homeNetKw = state.HomeNetKw;
        ReadOnlySpan<RegionRange> homeRanges = state.City.TransformerRanges;

        for (int t = transformers.Start; t < transformers.End; t++)
        {
            RegionRange range = homeRanges[t];
            double total = 0.0;

            for (int home = range.Start; home < range.End; home++)
            {
                total += homeNetKw[home];
            }

            transformerNetKw[t] = total;
        }
    }

    /// <summary>
    /// Step 7, second half. Circuits are the sum of their transformers and substations the sum of
    /// their circuits, both walked in index order.
    /// <para>
    /// <b>Deliberately serial, and the most important thing here for determinism</b> (decision 0039).
    /// Floating-point addition is not associative, so summing the same values in a different order
    /// gives a different result - and the order workers finish in is not reproducible. Doing the
    /// cross-region roll-up in a fixed order is what makes the totals identical at any thread count
    /// and under any partition. Accumulating circuit totals inside the parallel phase would be faster
    /// and would quietly break both properties 1.2 asks for.
    /// </para>
    /// </summary>
    internal static void RollUpCircuitsAndSubstations(SimState state)
    {
        City city = state.City;
        double[] circuitNetKw = state.CircuitNetKwWritable;
        double[] substationNetKw = state.SubstationNetKwWritable;
        ReadOnlySpan<double> transformerNetKw = state.TransformerNetKw;

        Array.Clear(circuitNetKw);
        Array.Clear(substationNetKw);

        // Transformer index order, not circuit order: this walks transformers once and adds each
        // into its circuit, so the addition order per circuit is the transformer numbering - fixed,
        // and independent of how many regions there were.
        for (int t = 0; t < transformerNetKw.Length; t++)
        {
            circuitNetKw[city.TransformerCircuitIndex[t]] += transformerNetKw[t];
        }

        for (int c = 0; c < circuitNetKw.Length; c++)
        {
            substationNetKw[city.CircuitSubstationIndex[c]] += circuitNetKw[c];
        }
    }
}
