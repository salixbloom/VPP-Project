using Shouldly;
using Sim.Core.Cities;
using Tests.Shared;
using Xunit;

namespace Tests.Shared.Tests;

/// <summary>
/// Tests <see cref="TestCityBuilder"/>.
/// <para>
/// A test helper that builds a malformed city is worse than no helper: every test using it would
/// assert against a topology the engine would never see, and could pass while the engine was
/// broken - or fail while it was fine. So the builder is held to the same invariants
/// <c>PLAN.md</c> 1.1 requires of the real generator.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class TestCityBuilderTests
{
    [Fact]
    public void The_plan_example_builds_three_homes_with_one_battery()
    {
        // PLAN.md's own wording: "3 homes on 1 transformer; home 2 has a 10 kWh battery".
        City city = TestCityBuilder.ThreeHomesOneBattery();

        city.HomeCount.ShouldBe(3);
        city.TransformerCount.ShouldBe(1);
        city.CircuitCount.ShouldBe(1);
        city.SubstationCount.ShouldBe(1);

        DeviceTable batteries = city.Devices.Single(t => t.Kind == DeviceKind.Battery);
        batteries.Count.ShouldBe(1);
        batteries.HomeIndices[0].ShouldBe(2);
        batteries.CapacityKwh[0].ShouldBe(10.0);
        batteries.MaxChargeKw[0].ShouldBe(5.0f);
    }

    [Fact]
    public void Ranges_tile_the_home_array_across_several_circuits()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 2)
            .WithTransformer(circuit: 0, homeCount: 3)
            .WithTransformer(circuit: 1, homeCount: 4)
            .Build();

        city.HomeCount.ShouldBe(9);
        city.CircuitCount.ShouldBe(2);
        city.TransformerCount.ShouldBe(3);

        // The same tiling invariant the generator must satisfy: contiguous, non-overlapping, and
        // covering every home.
        city.CircuitRanges[0].ShouldBe(new RegionRange(0, 5));
        city.CircuitRanges[1].ShouldBe(new RegionRange(5, 4));

        city.TransformerRanges[0].ShouldBe(new RegionRange(0, 2));
        city.TransformerRanges[1].ShouldBe(new RegionRange(2, 3));
        city.TransformerRanges[2].ShouldBe(new RegionRange(5, 4));

        // Every home agrees with the range it sits in.
        for (int c = 0; c < city.CircuitCount; c++)
        {
            RegionRange range = city.CircuitRanges[c];
            for (int home = range.Start; home < range.End; home++)
            {
                city.HomeCircuitIndex[home].ShouldBe(c);
            }
        }
    }

    /// <summary>
    /// Sparse circuit numbers are packed. A test saying "circuit 5" with no circuits 0 to 4 should
    /// get a one-circuit city, not six, five of them empty - an empty region would otherwise be
    /// handed to the engine's parallel loop.
    /// </summary>
    [Fact]
    public void Sparse_circuit_numbers_are_packed_densely()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 5, homeCount: 2)
            .WithTransformer(circuit: 9, homeCount: 1)
            .Build();

        city.CircuitCount.ShouldBe(2);
        city.HomeCircuitIndex[0].ShouldBe(0);
        city.HomeCircuitIndex[1].ShouldBe(0);
        city.HomeCircuitIndex[2].ShouldBe(1);
    }

    /// <summary>
    /// Out-of-order circuits are rejected rather than sorted. Sorting would silently renumber the
    /// home indices a test has already written assertions against.
    /// </summary>
    [Fact]
    public void Transformers_must_be_added_in_circuit_order()
    {
        TestCityBuilder builder = new TestCityBuilder()
            .WithTransformer(circuit: 3, homeCount: 1);

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(
            () => builder.WithTransformer(circuit: 1, homeCount: 1));

        exception.Message.ShouldContain("circuit order");
    }

    [Fact]
    public void A_device_on_a_nonexistent_home_is_rejected()
    {
        TestCityBuilder builder = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 2)
            .WithDevice(DeviceKind.Battery, [7]);

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(
            () => builder.Build());

        // Naming both the index and the city size is what makes this actionable.
        exception.Message.ShouldContain("7");
        exception.Message.ShouldContain("2 homes");
    }

    [Fact]
    public void An_empty_city_is_rejected()
    {
        Should.Throw<InvalidOperationException>(() => new TestCityBuilder().Build());

        // A transformer with no homes is allowed, but a city of only empty transformers is not:
        // there would be nothing to simulate.
        Should.Throw<InvalidOperationException>(
            () => new TestCityBuilder().WithTransformer(0, 0).Build());
    }

    [Fact]
    public void More_substations_than_circuits_is_rejected()
    {
        TestCityBuilder builder = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 1)
            .WithSubstations(3);

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(
            () => builder.Build());

        exception.Message.ShouldContain("substation");
    }

    [Fact]
    public void Device_home_indices_are_sorted_and_deduplicated()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 5)
            .WithDevice(DeviceKind.HeatPump, [4, 1, 1, 3])
            .Build();

        DeviceTable table = city.Devices.Single(t => t.Kind == DeviceKind.HeatPump);

        // Ascending and unique: the layout contract says a sweep touches homes in increasing order,
        // and a duplicate would give one home two of the same device.
        table.HomeIndices.ToArray().ShouldBe([1, 3, 4]);
    }

    [Fact]
    public void Substations_are_spread_over_circuits_in_contiguous_blocks()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 1)
            .WithTransformer(circuit: 1, homeCount: 1)
            .WithTransformer(circuit: 2, homeCount: 1)
            .WithTransformer(circuit: 3, homeCount: 1)
            .WithSubstations(2)
            .Build();

        // Blocks, not interleaved: circuits 0-1 on substation 0, circuits 2-3 on substation 1.
        // Interleaving would scatter each substation's circuits across the array.
        city.CircuitSubstationIndex.ToArray().ShouldBe([0, 0, 1, 1]);
    }

    [Fact]
    public void A_built_city_round_trips_through_the_file_format()
    {
        City original = TestCityBuilder.ThreeHomesOneBattery();

        using MemoryStream stream = new();
        CityFile.Write(stream, original);
        stream.Position = 0;
        City reloaded = CityFile.Read(stream);

        // A hand-built city must be as loadable as a generated one, or tests would be exercising a
        // shape the engine never sees.
        reloaded.HomeCount.ShouldBe(original.HomeCount);
        reloaded.Devices.Single(t => t.Kind == DeviceKind.Battery).CapacityKwh[0].ShouldBe(10.0);
    }
}
