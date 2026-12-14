using System.Globalization;
using System.Text.Json;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Xunit;

namespace Sim.Validation.Tests;

public sealed class SpokaneEquivalenceTests
{
    private const int HomeCount = 97_446;
    private static readonly JsonSerializerOptions ReportOptions = new() { WriteIndented = true };
    private const int Duration = 1_200;
    private const int LocalStart = (16 * 3600) + (50 * 60);

    [Fact]
    [Trait("Category", "Equivalence")]
    public void Full_city_matches_the_one_second_reference_across_device_and_broadcast_events()
    {
        string cache = Environment.GetEnvironmentVariable("VPP_VALIDATION_CACHE")
            ?? throw new InvalidOperationException("Set VPP_VALIDATION_CACHE to the verified Spokane data cache.");
        string report = Environment.GetEnvironmentVariable("VPP_EQUIVALENCE_OUTPUT")
            ?? throw new InvalidOperationException("Set VPP_EQUIVALENCE_OUTPUT to the equivalence artifact directory.");
        City city = CityFile.ReadFile(Path.Combine(cache, "spokane-city", "spokane.city"));
        Assert.Equal(HomeCount, city.HomeCount);
        Assert.Equal(172, city.CircuitCount);
        Assert.False(city.Thermostats.IsEmpty);
        Assert.Equal(HomeCount, city.Devices.Single(table => table.Kind == DeviceKind.BaseLoad).Count);

        GridBroadcasts grid = new(
            [new(90, -1.25f, 0), new(195, -1.25f, 0.004f), new(325, null, -0.006f),
             new(510, 0.75f, 0), new(740, null, 0), new(1020, null, 0.003f)], frequencyGainKw: 90);
        TestWeather weather = new();
        SimState expected = WithStoredEnergy(city);
        SimState actual = WithStoredEnergy(city);
        ReferenceEngine reference = new(expected, maxDegreeOfParallelism: 1, utcOffsetSeconds: LocalStart,
            weather: weather, broadcasts: grid);
        EventDrivenEngine events = new(actual, maxDegreeOfParallelism: 4, utcOffsetSeconds: LocalStart,
            weather: weather, broadcasts: grid);

        int[] checkpoints = [1, 89, 90, 91, 195, 196, 241, 326, 511, 600, 601, 741, 901, 1021, Duration];
        using MemoryStream expectedBytes = new();
        using MemoryStream actualBytes = new();
        using BinaryWriter expectedWriter = new(expectedBytes);
        using BinaryWriter actualWriter = new(actualBytes);
        bool imports = false;
        bool exports = false;
        double maxCircuitError = 0;
        foreach (int second in checkpoints)
        {
            reference.Run(second - (int)expected.SimTimeSeconds);
            events.AdvanceTo(second);
            expectedBytes.SetLength(0);
            actualBytes.SetLength(0);
            expectedBytes.Position = 0;
            actualBytes.Position = 0;
            expected.WriteCheckpoint(expectedWriter);
            actual.WriteCheckpoint(actualWriter);
            int different = expectedBytes.GetBuffer().AsSpan(0, (int)expectedBytes.Length)
                .SequenceCompareTo(actualBytes.GetBuffer().AsSpan(0, (int)actualBytes.Length));
            Assert.True(different == 0, $"The full-city checkpoint differs at simulation second {second}.");
            for (int circuit = 0; circuit < city.CircuitCount; circuit++)
            {
                maxCircuitError = Math.Max(maxCircuitError, Math.Abs(expected.CircuitNetKw[circuit] - actual.CircuitNetKw[circuit]));
            }

            foreach (float load in actual.HomeNetKw)
            {
                imports |= load > 0;
                exports |= load < 0;
            }
        }

        Assert.True(imports && exports, "The comparison must include both imports and exports.");
        DeviceEventStatistics stats = events.Statistics;
        long homeSeconds = (long)city.HomeCount * Duration;
        int chargers = city.Devices.Single(table => table.Kind == DeviceKind.EvCharger).Count;
        Assert.InRange(stats.OccupancyEvaluations, 1, homeSeconds / 20);
        Assert.InRange(stats.ThermalEvaluations, 1, homeSeconds / 4);
        Assert.InRange(stats.EvEvaluations, 1, (long)chargers * Duration / 4);
        Assert.True(stats.UnconstrainedBatterySteps > 0, "The scenario must exercise the battery energy-margin deadline.");
        Directory.CreateDirectory(report);
        object metrics = new
        {
            cityHomes = city.HomeCount,
            cityCircuits = city.CircuitCount,
            simulatedSeconds = Duration,
            referenceWorkers = 1,
            eventWorkers = 4,
            checkpoints,
            exactCheckpointMatches = checkpoints.Length,
            maxCircuitErrorKw = maxCircuitError,
            meteredHomeSeconds = homeSeconds,
            evRows = chargers,
            stats.OccupancyEvaluations,
            stats.ThermalEvaluations,
            stats.EvEvaluations,
            stats.UnconstrainedBatterySteps,
        };
        File.WriteAllText(Path.Combine(report, "spokane-equivalence.json"),
            JsonSerializer.Serialize(metrics, ReportOptions) + "\n");
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{city.HomeCount:N0} homes, {checkpoints.Length} bit-identical checkpoints, {stats.OccupancyEvaluations:N0} occupancy evaluations."));
    }

    private static SimState WithStoredEnergy(City city)
    {
        SimState state = new(city);
        DeviceState batteries = state.Devices.Single(table => table.Kind == DeviceKind.Battery);
        for (int row = 0; row < batteries.Count; row++)
        {
            batteries.StateOfChargeFractionWritable[row] = (row % 3) switch
            {
                0 => 0.20002f,
                1 => 0.5f,
                _ => 0.99998f,
            };
        }

        return state;
    }

    private sealed class TestWeather : IEventWeatherSource
    {
        public WeatherSample Sample(long simTimeSeconds) => simTimeSeconds switch
        {
            < 240 => new(-12, 420),
            < 600 => new(-9, 180),
            < 900 => new(-15, 0),
            _ => new(-11, 140),
        };

        public long NextChangeAfter(long simTimeSeconds) => simTimeSeconds switch
        {
            < 240 => 240,
            < 600 => 600,
            < 900 => 900,
            _ => long.MaxValue,
        };
    }
}
