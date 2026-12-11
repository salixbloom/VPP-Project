using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// Tests <see cref="RegionPartition"/>, including its rejections.
/// <para>
/// <see cref="RegionPartition.Validate"/> is the safety net the whole lock-free design rests on: a
/// gap means homes silently never step, and an overlap means two workers write one slot, which
/// surfaces as results that change with thread count rather than as a crash. Its failure paths were
/// untested when 1.2 was first written - the engine only ever constructs valid partitions, so
/// nothing exercised them.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class RegionPartitionTests
{
    private static City ThreeCircuits() =>
        new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 4)
            .WithTransformer(circuit: 0, homeCount: 3)
            .WithTransformer(circuit: 1, homeCount: 5)
            .WithTransformer(circuit: 1, homeCount: 2)
            .WithTransformer(circuit: 2, homeCount: 6)
            .Build();

    [Fact]
    public void Per_circuit_gives_one_region_per_circuit_and_tiles_the_city()
    {
        City city = ThreeCircuits();
        RegionPartition partition = RegionPartition.PerCircuit(city);

        partition.RegionCount.ShouldBe(city.CircuitCount);
        partition.Validate(city);

        // Region 0 owns circuit 0's two transformers and their seven homes.
        partition.HomeRanges[0].ShouldBe(new RegionRange(0, 7));
        partition.TransformerRanges[0].ShouldBe(new RegionRange(0, 2));

        partition.HomeRanges[2].ShouldBe(new RegionRange(14, 6));
        partition.TransformerRanges[2].ShouldBe(new RegionRange(4, 1));
    }

    [Fact]
    public void Splitting_produces_more_regions_that_still_tile_the_city()
    {
        City city = ThreeCircuits();

        foreach (int pieces in new[] { 1, 2, 3, 10 })
        {
            RegionPartition partition = RegionPartition.SplitCircuits(city, pieces);

            // Must still tile exactly, however it was carved.
            partition.Validate(city);

            partition.RegionCount.ShouldBeGreaterThanOrEqualTo(city.CircuitCount);
        }
    }

    /// <summary>
    /// A split can never exceed the transformer count of a circuit: a region with no transformers
    /// owns no homes and would only add scheduling overhead, and one straddling a transformer would
    /// race.
    /// </summary>
    [Fact]
    public void Splitting_never_makes_more_regions_than_there_are_transformers()
    {
        City city = ThreeCircuits();

        RegionPartition partition = RegionPartition.SplitCircuits(city, 100);

        partition.RegionCount.ShouldBe(
            city.TransformerCount, "each region should end up owning exactly one transformer");
        partition.Validate(city);

        for (int r = 0; r < partition.RegionCount; r++)
        {
            partition.TransformerRanges[r].Count.ShouldBe(1);
            partition.HomeRanges[r].Count.ShouldBeGreaterThan(0);
        }
    }

    [Fact]
    public void Splitting_by_a_non_positive_count_is_rejected()
    {
        City city = ThreeCircuits();

        Should.Throw<ArgumentOutOfRangeException>(() => RegionPartition.SplitCircuits(city, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => RegionPartition.SplitCircuits(city, -1));
    }

    /// <summary>
    /// Validation must reject a partition built for a different city, which is the realistic way a
    /// mismatch arrives - a city regenerated at a different size while a partition is reused.
    /// </summary>
    [Fact]
    public void A_partition_for_a_different_city_is_rejected()
    {
        City small = ThreeCircuits();
        City large = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 4)
            .WithTransformer(circuit: 0, homeCount: 3)
            .WithTransformer(circuit: 1, homeCount: 5)
            .WithTransformer(circuit: 1, homeCount: 2)
            .WithTransformer(circuit: 2, homeCount: 6)
            .WithTransformer(circuit: 2, homeCount: 8)
            .Build();

        RegionPartition partition = RegionPartition.PerCircuit(small);

        ArgumentException exception = Should.Throw<ArgumentException>(
            () => partition.Validate(large));

        // The message must say what disagreed, or a mismatch is a guessing game. A partition for a
        // SMALLER city under-covers a larger one, which the coverage check at the end reports.
        exception.Message.ShouldContain("partition covers");
    }

    /// <summary>
    /// The engine validates on construction, so a mismatched partition fails where it is wired up
    /// rather than as a wrong answer several ticks later.
    /// </summary>
    [Fact]
    public void The_engine_rejects_a_partition_that_does_not_fit_its_city()
    {
        City small = ThreeCircuits();
        City other = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 1)
            .Build();

        RegionPartition partition = RegionPartition.PerCircuit(small);
        SimState state = new(other);

        ArgumentException exception = Should.Throw<ArgumentException>(
            () => new ReferenceEngine(state, partition));

        // Must name the mismatch, not throw IndexOutOfRangeException from indexing past the end -
        // which is what it did before this test existed.
        exception.Message.ShouldContain("built for a different city");
    }

    /// <summary>
    /// A single-transformer city is the degenerate case: one region, one transformer, and the
    /// engine's no-Parallel.For path.
    /// </summary>
    [Fact]
    public void A_single_transformer_city_partitions_and_steps()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 1)
            .WithDevice(DeviceKind.BaseLoad, [0])
            .Build();

        RegionPartition partition = RegionPartition.PerCircuit(city);
        partition.RegionCount.ShouldBe(1);
        partition.Validate(city);

        SimState state = new(city);

        new ReferenceEngine(state, partition).Step();

        // The same value must appear at every level, since there is exactly one home. Compared
        // against the engine's own computed base load rather than an injected constant: local
        // control owns device power now that the engine wiring has landed, so an injected value
        // would simply be overwritten and the assertion would be testing the test.
        float power = state.Devices[0].PowerKw[0];

        power.ShouldBeGreaterThan(0f, "the single home should draw a real base load");
        state.HomeNetKw[0].ShouldBe(power);
        state.TransformerNetKw[0].ShouldBe(power, 1e-6);
        state.CircuitNetKw[0].ShouldBe(power, 1e-6);
        state.SubstationNetKw[0].ShouldBe(power, 1e-6);
    }
}
