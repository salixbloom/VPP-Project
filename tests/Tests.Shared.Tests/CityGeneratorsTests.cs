using CsCheck;
using Shouldly;
using Sim.Core.Cities;
using Tests.Shared;
using Xunit;

namespace Tests.Shared.Tests;

/// <summary>
/// Checks that <see cref="CityGenerators"/> produces well-formed cities.
/// <para>
/// This is the same argument as for the message generators: a generator that drifted outside the
/// invariants would weaken every property test built on it without failing anything itself. These
/// are the tests that would notice.
/// </para>
/// </summary>
[Trait("Category", "Property")]
public sealed class CityGeneratorsTests
{
    [Fact]
    public void Generated_cities_are_well_formed()
    {
        CityGenerators.City.Sample(AssertWellFormed);
    }

    [Fact]
    public void Generated_cities_with_devices_are_well_formed()
    {
        CityGenerators.CityWithDevices.Sample(AssertWellFormed);
    }

    /// <summary>
    /// Both edges must be reachable: a device-free city and a city where every home has one. A
    /// generator that only ever produced middling adoption would never exercise the zero-device
    /// path that the file format and the engine both have to handle.
    /// </summary>
    [Fact]
    public void Device_generation_reaches_both_extremes()
    {
        bool sawNoOptionalDevices = false;
        bool sawManyDevices = false;

        CityGenerators.CityWithDevices.Sample(
            city =>
            {
                int optional = city.Devices
                    .Where(t => t.Kind != DeviceKind.BaseLoad)
                    .Sum(t => t.Count);

                if (optional == 0)
                {
                    sawNoOptionalDevices = true;
                }
                else if (optional >= city.HomeCount)
                {
                    sawManyDevices = true;
                }
            },
            iter: 200);

        sawNoOptionalDevices.ShouldBeTrue("a device-free city must be reachable");
        sawManyDevices.ShouldBeTrue("a heavily-equipped city must be reachable");
    }

    [Fact]
    public void Generated_cities_round_trip_through_the_file_format()
    {
        CityGenerators.CityWithDevices.Sample(city =>
        {
            using MemoryStream first = new();
            CityFile.Write(first, city);
            byte[] written = first.ToArray();

            using MemoryStream input = new(written);
            City reloaded = CityFile.Read(input);

            using MemoryStream second = new();
            CityFile.Write(second, reloaded);

            second.ToArray().ShouldBe(written);
        });
    }

    private static void AssertWellFormed(City city)
    {
        city.HomeCount.ShouldBeGreaterThan(0);
        city.CircuitCount.ShouldBeGreaterThan(0);
        city.TransformerCount.ShouldBeGreaterThan(0);
        city.SubstationCount.ShouldBeGreaterThan(0);

        // Ranges tile the home array - the invariant the parallel decomposition rests on.
        AssertTiles(city.CircuitRanges, city.HomeCount, "circuit");
        AssertTiles(city.TransformerRanges, city.HomeCount, "transformer");

        for (int home = 0; home < city.HomeCount; home++)
        {
            int transformer = city.HomeTransformerIndex[home];
            int circuit = city.HomeCircuitIndex[home];

            transformer.ShouldBeInRange(0, city.TransformerCount - 1);
            circuit.ShouldBeInRange(0, city.CircuitCount - 1);
            city.TransformerCircuitIndex[transformer].ShouldBe(circuit);
        }

        for (int c = 0; c < city.CircuitCount; c++)
        {
            city.CircuitSubstationIndex[c].ShouldBeInRange(0, city.SubstationCount - 1);
        }

        HashSet<uint> deviceIds = [];
        foreach (DeviceTable table in city.Devices)
        {
            int previous = -1;
            for (int i = 0; i < table.Count; i++)
            {
                int home = table.HomeIndices[i];
                home.ShouldBeInRange(0, city.HomeCount - 1);
                home.ShouldBeGreaterThan(previous, "device home indices must ascend");
                previous = home;

                deviceIds.Add(table.DeviceIds[i])
                    .ShouldBeTrue($"device id {table.DeviceIds[i]} is used twice");
            }
        }
    }

    private static void AssertTiles(
        ReadOnlySpan<RegionRange> ranges, int homeCount, string level)
    {
        int expectedStart = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            ranges[i].Start.ShouldBe(expectedStart, $"{level} {i} must be contiguous");
            ranges[i].Count.ShouldBeGreaterThanOrEqualTo(0);
            expectedStart = ranges[i].End;
        }

        expectedStart.ShouldBe(homeCount, $"{level} ranges must cover every home");
    }
}
