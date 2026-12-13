namespace Sim.CityBuilder;

internal readonly record struct SpokaneHome(string Tract, SpokaneStock Donor, HousingProfile Categories)
{
    internal bool StructureProxy => SpokaneHousing.Bands[SpokaneHousing.Structure][Categories.Structure] != Donor.Bands.Structure;

    internal bool VintageProxy => Categories.Vintage == 0
        || SpokaneHousing.Bands[SpokaneHousing.Vintage][Categories.Vintage] != Donor.Bands.Vintage;

    internal bool FuelProxy => SpokaneHousing.Bands[SpokaneHousing.Fuel][Categories.Fuel] != Donor.Bands.Fuel;

    internal bool TenureProxy => Categories.Tenure != Donor.Bands.Tenure;
}

internal static class SpokaneSampler
{
    // Keep these streams independent of the synthetic city generator and its adoption draws.
    private const ulong HeatingDraw = 101;
    private const ulong DonorDraw = 102;
    private const ulong StructureDraw = 103;
    private const ulong VintageDraw = 104;
    private const ulong TenureDraw = 105;

    internal static SpokaneHome[] Sample(SpokaneInputs inputs, ulong seed)
    {
        Dictionary<uint, SpokaneStock[]> stock = inputs.Stock.GroupBy(row => row.Puma)
            .ToDictionary(group => group.Key, group => group.ToArray());
        SpokaneHome[] homes = new SpokaneHome[inputs.Tracts.Sum(tract => tract.Count)];
        int nextHome = 0;
        foreach (SpokaneTract tract in inputs.Tracts)
        {
            SampleTract(tract, stock, homes.AsSpan(nextHome, tract.Count), seed, nextHome);
            nextHome += tract.Count;
        }

        return homes;
    }

    private static void SampleTract(
        SpokaneTract tract, Dictionary<uint, SpokaneStock[]> stock, Span<SpokaneHome> homes, ulong seed, int ordinal)
    {
        int[][] remaining = tract.Margins.Select(margin => (int[])margin.Clone()).ToArray();
        int[][] bandCounts = remaining.Select((margin, dimension) =>
        {
            int[] counts = new int[margin.Length];
            for (int category = 0; category < counts.Length; category++)
            {
                counts[SpokaneHousing.Bands[dimension][category]] += margin[category];
            }

            return counts;
        }).ToArray();

        // Normalize inside each PUMA so its tract overlap controls the prior even when a PUMA
        // contributes more published candidates than a neighbouring PUMA.
        List<(SpokaneStock Stock, double Weight)> candidates = new();
        foreach (SpokanePuma overlap in tract.Pumas)
        {
            SpokaneStock[] local = stock[overlap.Id];
            double scale = ((double)overlap.Land / overlap.TractLand) / local.Sum(row => row.Weight);
            candidates.AddRange(local.Select(row => (row, row.Weight * scale)));
        }

        double[][] priorMass = bandCounts.Select(band => new double[band.Length]).ToArray();
        foreach ((SpokaneStock donor, double prior) in candidates)
        {
            HousingProfile bands = donor.Bands;
            priorMass[SpokaneHousing.Structure][bands.Structure] += prior;
            priorMass[SpokaneHousing.Vintage][bands.Vintage] += prior;
            if (bands.Tenure >= 0)
            {
                priorMass[SpokaneHousing.Tenure][bands.Tenure] += prior;
            }
        }

        double[] cumulative = new double[candidates.Count];
        int[] eligible = new int[candidates.Count];
        for (int home = 0; home < homes.Length; home++)
        {
            ulong coordinate = (ulong)(ordinal + home);
            int fuel = TakeCategory(SpokaneHousing.Fuel, -1,
                SplitMix64.Mix(seed, HeatingDraw, coordinate), remaining, bandCounts);
            int fuelBand = SpokaneHousing.Bands[SpokaneHousing.Fuel][fuel];

            int bestPenalty = int.MaxValue;
            int count = 0;
            double total = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                (SpokaneStock donor, double prior) = candidates[i];
                HousingProfile bands = donor.Bands;
                int penalty = (bands.Fuel == fuelBand ? 0 : 8)
                    + (Available(bandCounts[SpokaneHousing.Structure], bands.Structure) ? 0 : 4)
                    + (Available(bandCounts[SpokaneHousing.Vintage], bands.Vintage) ? 0 : 2)
                    + (Available(bandCounts[SpokaneHousing.Tenure], bands.Tenure) ? 0 : 1);
                if (penalty > bestPenalty)
                {
                    continue;
                }

                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    count = 0;
                    total = 0;
                }

                // Among equally compatible donors, reserve sampling weight for categories whose
                // remaining ACS demand is high relative to their representation in the local stock.
                double stockPressure = Pressure(SpokaneHousing.Structure, bands.Structure, bandCounts, priorMass)
                    * Pressure(SpokaneHousing.Vintage, bands.Vintage, bandCounts, priorMass);
                double tenurePressure = Pressure(SpokaneHousing.Tenure, bands.Tenure, bandCounts, priorMass);
                total += prior * Math.Sqrt(stockPressure) * tenurePressure;
                eligible[count] = i;
                cumulative[count++] = total;
            }

            double draw = SplitMix64.NextDouble(seed, DonorDraw, coordinate) * total;
            int entry = Array.BinarySearch(cumulative, 0, count, draw);
            entry = entry < 0 ? ~entry : entry + 1;
            SpokaneStock selected = candidates[eligible[Math.Min(entry, count - 1)]].Stock;
            HousingProfile selectedBands = selected.Bands;
            homes[home] = new SpokaneHome(tract.Geoid, selected, new HousingProfile(
                TakeCategory(SpokaneHousing.Structure, selectedBands.Structure,
                    SplitMix64.Mix(seed, StructureDraw, coordinate), remaining, bandCounts),
                TakeCategory(SpokaneHousing.Vintage, selectedBands.Vintage,
                    SplitMix64.Mix(seed, VintageDraw, coordinate), remaining, bandCounts),
                fuel,
                TakeCategory(SpokaneHousing.Tenure, selectedBands.Tenure,
                    SplitMix64.Mix(seed, TenureDraw, coordinate), remaining, bandCounts)));
        }
    }

    private static bool Available(int[] bandCounts, int band) => band >= 0 && bandCounts[band] > 0;

    private static double Pressure(int dimension, int band, int[][] counts, double[][] priorMass) =>
        Available(counts[dimension], band) ? counts[dimension][band] / priorMass[dimension][band] : 1.0;

    private static int TakeCategory(int dimension, int preferredBand, ulong random, int[][] remaining, int[][] bandCounts)
    {
        int[] counts = remaining[dimension];
        int[] bands = SpokaneHousing.Bands[dimension];
        bool restrict = Available(bandCounts[dimension], preferredBand);
        int total = restrict ? bandCounts[dimension][preferredBand] : counts.Sum();
        int draw = (int)(((UInt128)random * (uint)total) >> 64);
        for (int i = 0; i < counts.Length; i++)
        {
            if (restrict && bands[i] != preferredBand)
            {
                continue;
            }

            if (draw < counts[i])
            {
                counts[i]--;
                bandCounts[dimension][bands[i]]--;
                return i;
            }

            draw -= counts[i];
        }

        throw new InvalidOperationException($"No remaining ACS category for {SpokaneHousing.Dimensions[dimension]}.");
    }
}
