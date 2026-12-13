using System.Globalization;
using Shouldly;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Core.Thermal;
using Xunit;

namespace Sim.CityBuilder.Tests;

public sealed class SpokaneTests
{
    private const string Tract = "53063000100";
    private const uint Puma = 5310501;

    [Fact]
    [Trait("Category", "Unit")]
    public Task Parses_normalized_stock_and_reports_unsupported_new_vintage()
    {
        DirectoryInfo source = Directory.CreateTempSubdirectory("spokane-source-");
        try
        {
            WriteFixture(source.FullName);
            SpokaneInputs inputs = SpokaneInputs.Load(source.FullName);
            SpokaneStock stock = inputs.Stock.Single();
            SpokaneHome[] homes = SpokaneSampler.Sample(inputs, 4);
            string[] lines = homes.Select(home => FormattableString.Invariant(
                $"{home.Tract}, {home.Donor.BuildingId}, {home.Donor.Puma}, {SpokaneHousing.Categories[1][home.Categories.Vintage]}, vintage proxy={home.VintageProxy}"))
                .Order(StringComparer.Ordinal)
                .ToArray();

            return Verify(FormattableString.Invariant(
                $"Stock {stock.BuildingId}, peak {stock.PeakKw:F1} kW, heat pump {stock.HeatPump}\n{string.Join('\n', lines)}"));
        }
        finally
        {
            DeleteFixture(source);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Rejects_a_duplicate_margin_cell()
    {
        DirectoryInfo source = Directory.CreateTempSubdirectory("spokane-source-");
        try
        {
            WriteFixture(source.FullName);
            string path = Path.Combine(source.FullName, SpokaneInputs.HousingFile);
            File.AppendAllText(path, $"{Tract},vintage,2020+,1,1\n");
            Should.Throw<FormatException>(() => SpokaneInputs.Load(source.FullName))
                .Message.ShouldContain("duplicate ACS estimate");
        }
        finally
        {
            DeleteFixture(source);
        }
    }

    [Fact]
    [Trait("Category", "Statistical")]
    public void Fits_each_detailed_margin_and_preserves_weighted_overlapping_donors()
    {
        int[][] margins = EmptyMargins();
        margins[0][0] = 6000;
        margins[0][1] = 2000;
        margins[1][0] = 1000;
        margins[1][1] = 7000;
        margins[2][2] = 8000;
        margins[3][0] = 5000;
        margins[3][1] = 3000;
        SpokaneTract tract = new(Tract, 8000, margins,
            [new(Puma, 1, 4), new(Puma + 1, 3, 4)]);
        SpokaneStock[] donors = Enumerable.Range(0, 8).Select(index =>
            new SpokaneStock((uint)(index + 1), index < 4 ? Puma : Puma + 1,
                1, new HousingProfile(index % 2, 1, 2, (index / 2) % 2), true, 6, new HourlyThermostat(ThermostatValues(), ThermostatValues()))).ToArray();
        SpokaneInputs inputs = new([tract], donors);

        SpokaneCity result = SpokaneCity.Build(inputs, CityParameters.Small with { Seed = 1905 });
        SpokanePackage.Validate(inputs, result, result.City);
        result.Homes.Count(home => home.Categories.Vintage == 0).ShouldBe(1000);
        result.Homes.Count(home => home.VintageProxy).ShouldBe(1000);
        result.Homes.Count(home => home.StructureProxy || home.FuelProxy || home.TenureProxy).ShouldBe(0);
        // Both PUMAs have the same support. Their relative selection follows the overlap weight
        // even as quota constraints eliminate categories. Binomial 5-sigma bound is about 194.
        result.Homes.Count(home => home.Donor.Puma == Puma).ShouldBeInRange(1800, 2200);
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Every_rated_parent_contains_a_contiguous_under_capacity_sum()
    {
        for (ulong seed = 20; seed < 32; seed++)
        {
            double[] homePeaks = Enumerable.Range(0, 8000)
                .Select(index => 1.0 + (0.5 * SplitMix64.NextInt(seed, 1, (ulong)index, 135))).ToArray();
            SpokaneGrid grid = SpokaneGrid.Size(homePeaks);
            grid.Substations.Length.ShouldBeGreaterThan(1, $"seed {seed}");
            Check(grid.Transformers, homePeaks, seed);
            Check(grid.Circuits, grid.Transformers.Select(row => row.DesignKw).ToArray(), seed);
            Check(grid.Substations, grid.Circuits.Select(row => row.DesignKw).ToArray(), seed);
        }
    }

    [Fact]
    [Trait("Category", "Determinism")]
    public void Publishes_identical_packages_and_detects_a_changed_sidecar()
    {
        DirectoryInfo source = Directory.CreateTempSubdirectory("spokane-bundle-");
        string first = Path.Combine(source.FullName, "first");
        string second = Path.Combine(source.FullName, "second");
        try
        {
            WriteFixture(source.FullName);
            CityParameters parameters = CityParameters.Small with { ScheduleMix = [0, 0, 0, 1] };
            SpokaneCity bundle = SpokanePackage.Build(source.FullName, first + Path.DirectorySeparatorChar, parameters, verify: false);
            _ = SpokanePackage.Build(source.FullName, first, parameters, verify: false);
            _ = SpokanePackage.Build(source.FullName, second, parameters, verify: false);
            foreach (string file in new[] { "spokane.city", "grid.csv", "homes.csv" })
            {
                File.ReadAllBytes(Path.Combine(first, file)).ShouldBe(File.ReadAllBytes(Path.Combine(second, file)));
            }

            City loaded = CityFile.ReadFile(Path.Combine(first, "spokane.city"));
            loaded.HomeCount.ShouldBe(4);
            loaded.HomeScheduleIndex.ToArray().ShouldBe([3, 3, 3, 3]);
            bundle.City.Devices.Single(table => table.Kind == DeviceKind.HeatPump).Count.ShouldBe(4);
            _ = SpokanePackage.Build(source.FullName, first, parameters, verify: true);
            File.AppendAllText(Path.Combine(first, "grid.csv"), "bad data");
            Should.Throw<IOException>(() => SpokanePackage.Build(source.FullName, first, parameters, verify: true));
        }
        finally
        {
            foreach (string folder in new[] { first, second })
            {
                if (Directory.Exists(folder))
                {
                    foreach (string file in Directory.EnumerateFiles(folder))
                    {
                        File.Delete(file);
                    }

                    Directory.Delete(folder);
                }
            }

            DeleteFixture(source);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Spokane_cli_rejects_replacing_acs_counts_or_observed_hvac()
    {
        CityOptions options = CityOptions.Parse(["--verify-spokane", "input", "--out", "cities", "--seed", "22"]);
        options.VerifySpokane.ShouldBeTrue();
        options.SpokaneData.ShouldBe("input");
        options.Parameters.Seed.ShouldBe(22UL);
        Should.Throw<ArgumentException>(() => CityOptions.Parse(
            ["--spokane", "input", "--out", "cities", "--homes", "5"]));
        Should.Throw<ArgumentException>(() => CityOptions.Parse(
            ["--spokane", "input", "--out", "cities", "--heat-pump", "0"]));
    }

    [Theory]
    [InlineData(SpokaneInputs.StockFile, "252.3", "NaN", "finite number")]
    [InlineData(SpokaneInputs.StockFile, "252.3", "0", "Invalid weight")]
    [InlineData(SpokaneInputs.StockFile, "7.5", "-1", "Invalid weight")]
    [InlineData(SpokaneInputs.StockFile, "heat-pump", "unknown", "Invalid HVAC classification")]
    [InlineData(SpokaneInputs.StockFile, "Single-Family Detached", "\"Detached, unparsed\"", "invalid columns")]
    [InlineData(SpokaneInputs.PumaFile, "101,101", "102,101", "Invalid 2010 PUMA land overlap")]
    [InlineData(SpokaneInputs.PumaFile, "101,101", "100,101", "incomplete PUMA coverage")]
    [InlineData(SpokaneInputs.HousingFile, "53063000100", "CA063000100", "Washington GEOID")]
    [InlineData(SpokaneInputs.HousingFile, "city_estimate", "estimated", "unexpected header")]
    [Trait("Category", "Unit")]
    public void Rejects_damaged_normalized_inputs(string file, string original, string corrupt, string error)
    {
        DirectoryInfo source = Directory.CreateTempSubdirectory("spokane-source-");
        try
        {
            WriteFixture(source.FullName);
            string path = Path.Combine(source.FullName, file);
            string input = File.ReadAllText(path);
            input.ShouldContain(original);
            File.WriteAllText(path, input.Replace(original, corrupt, StringComparison.Ordinal));
            Should.Throw<FormatException>(() => SpokaneInputs.Load(source.FullName)).Message.ShouldContain(error);
        }
        finally
        {
            DeleteFixture(source);
        }
    }

    [Theory]
    [InlineData("Single-Family Attached", "1980-99", "Natural Gas", "Renter", 1, 3, 0, 1)]
    [InlineData("Multi-Family with 2 - 4 Units", "1960-79", "Propane", "", 2, 5, 1, -1)]
    [InlineData("Multi-Family with 5+ Units", "1940-59", "Fuel Oil", "Owner", 4, 7, 3, 0)]
    [InlineData("Mobile Home", "<1940", "Other Fuel", "Owner", 8, 9, 4, 0)]
    [InlineData("Single-Family Detached", "2000-09", "None", "Owner", 0, 2, 8, 0)]
    [Trait("Category", "Unit")]
    public void Preserves_comparable_resstock_bands(
        string structure, string vintage, string fuel, string tenure,
        int structureBand, int vintageBand, int fuelBand, int tenureBand)
    {
        SpokaneHousing.StockBands(["1", "5310501", "1", structure, vintage, fuel, tenure])
            .ShouldBe(new HousingProfile(structureBand, vintageBand, fuelBand, tenureBand));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Sparse_fuel_support_fits_census_and_uses_the_assigned_equipment_model()
    {
        int[][] margins = EmptyMargins();
        margins[0][0] = 3;
        margins[1][9] = 3;
        margins[2][0] = 1;
        margins[2][2] = 1;
        margins[2][8] = 1;
        margins[3][0] = 3;
        SpokaneInputs inputs = new(
            [new(Tract, 3, margins, [new(Puma, 1, 1)])],
            [new(1, Puma, 1.0, new HousingProfile(0, 9, 0, 0), HeatPump: false, PeakKw: 8.0, new HourlyThermostat(ThermostatValues(), ThermostatValues()))]);
        SpokaneCity spokane = SpokaneCity.Build(inputs, CityParameters.Small);
        SpokanePackage.Validate(inputs, spokane, spokane.City);

        spokane.Homes.Count(home => home.FuelProxy).ShouldBe(2);
        int electric = Array.FindIndex(spokane.Homes, home => home.Categories.Fuel == SpokaneHousing.Electricity);
        int unheated = Array.FindIndex(spokane.Homes, home => home.Categories.Fuel == SpokaneHousing.NoHeat);
        spokane.City.HomeArchetypeIndex[electric].ShouldBe(1);
        DeviceTable hvac = spokane.City.Devices.Single(table => table.Kind == DeviceKind.HeatPump);
        hvac.HomeIndices.ToArray().ShouldContain(electric);
        hvac.HomeIndices.ToArray().ShouldNotContain(unheated);
        hvac.Enrolled.ToArray().ShouldAllBe(enrolled => !enrolled);
    }

    private static void Check(RatedRange[] nodes, double[] peaks, ulong seed)
    {
        int start = 0;
        foreach (RatedRange node in nodes)
        {
            node.Children.Start.ShouldBe(start, $"seed {seed}");
            node.Children.Count.ShouldBePositive($"seed {seed}");
            double sum = 0;
            for (int child = start; child < node.Children.End; child++)
            {
                sum += peaks[child];
            }

            sum.ShouldBe(node.DesignKw, $"seed {seed}");
            sum.ShouldBeLessThanOrEqualTo(node.RatingKw * 0.8, $"seed {seed}");
            start = node.Children.End;
        }

        start.ShouldBe(peaks.Length, $"seed {seed}");
    }

    private static float[] ThermostatValues() =>
        Enumerable.Range(0, HourlyThermostat.ValuesPerDay).Select(i => i % 2 == 0 ? 20f : 24f).ToArray();

    private static int[][] EmptyMargins() => SpokaneHousing.Categories.Select(labels => new int[labels.Length]).ToArray();

    private static void WriteFixture(string path)
    {
        int[][] counts = EmptyMargins();
        counts[0][0] = 4;
        counts[1][0] = 1;
        counts[1][1] = 3;
        counts[2][2] = 4;
        counts[3][0] = 4;
        using (StreamWriter housing = new(Path.Combine(path, SpokaneInputs.HousingFile)))
        {
            housing.WriteLine(SpokaneInputs.HousingHeader);
            housing.WriteLine($"{Tract},households,all,4,4");
            for (int dimension = 0; dimension < counts.Length; dimension++)
            {
                for (int category = 0; category < counts[dimension].Length; category++)
                {
                    housing.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{Tract},{SpokaneHousing.Dimensions[dimension]},{SpokaneHousing.Categories[dimension][category]},{counts[dimension][category]},{counts[dimension][category]}"));
                }
            }
        }

        File.WriteAllText(Path.Combine(path, SpokaneInputs.PumaFile),
            FormattableString.Invariant($"{SpokaneInputs.PumaHeader}\n{Tract},{Puma},101,101\n"));
        string thermostat = string.Join('|', ThermostatValues().Select(value => value.ToString(CultureInfo.InvariantCulture)));
        File.WriteAllText(Path.Combine(path, SpokaneInputs.StockFile),
            FormattableString.Invariant($"{SpokaneInputs.StockHeader}\n123,{Puma},252.3,Single-Family Detached,2010s,Electricity,Owner,heat-pump,7.5,{thermostat},{thermostat}\n"));
    }

    private static void DeleteFixture(DirectoryInfo directory)
    {
        foreach (string file in Directory.EnumerateFiles(directory.FullName))
        {
            File.Delete(file);
        }

        directory.Delete();
    }
}
