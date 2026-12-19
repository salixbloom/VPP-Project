using Shouldly;
using Vpp.Dispatch;
using Xunit;

namespace Vpp.Dispatch.Tests;

[Trait("Category", "Unit")]
public sealed class TargetAllocatorTests
{
    [Fact]
    public void A_single_candidate_with_ample_capacity_takes_the_whole_target()
    {
        IReadOnlyList<Allocation> allocations = TargetAllocator.Allocate([(1u, 10f)], targetKw: 6f);

        allocations.Single().DeviceId.ShouldBe(1u);
        allocations.Single().SetpointKw.ShouldBe(-6f);
    }

    [Fact]
    public void Candidates_are_taken_largest_capacity_first()
    {
        IReadOnlyList<Allocation> allocations = TargetAllocator.Allocate(
            [(1u, 10f), (2u, 50f), (3u, 20f)], targetKw: 50f);

        // Device 2 (50 kW) alone covers the target - devices 1 and 3 are never touched.
        allocations.Single().DeviceId.ShouldBe(2u);
        allocations.Single().SetpointKw.ShouldBe(-50f);
    }

    [Fact]
    public void A_target_exceeding_total_capacity_allocates_every_candidate_in_full_without_exceeding_it()
    {
        IReadOnlyList<Allocation> allocations = TargetAllocator.Allocate(
            [(1u, 10f), (2u, 20f)], targetKw: 100f);

        allocations.Count.ShouldBe(2);
        allocations.Sum(a => Math.Abs(a.SetpointKw)).ShouldBe(30f);
        allocations.Single(a => a.DeviceId == 1).SetpointKw.ShouldBe(-10f);
        allocations.Single(a => a.DeviceId == 2).SetpointKw.ShouldBe(-20f);
    }

    [Fact]
    public void A_zero_or_negative_capacity_candidate_is_never_allocated_a_share()
    {
        IReadOnlyList<Allocation> allocations = TargetAllocator.Allocate(
            [(1u, 0f), (2u, -5f), (3u, 10f)], targetKw: 100f);

        allocations.Count.ShouldBe(1);
        allocations.Single().DeviceId.ShouldBe(3u);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-5f)]
    public void A_non_positive_target_allocates_nothing(float targetKw)
    {
        TargetAllocator.Allocate([(1u, 10f)], targetKw).ShouldBeEmpty();
    }

    [Fact]
    public void An_empty_candidate_list_allocates_nothing()
    {
        TargetAllocator.Allocate([], targetKw: 10f).ShouldBeEmpty();
    }

    /// <summary>
    /// PLAN-phase2.md 2.6: "allocation-sums-to-target" - a deterministic sweep, not randomized
    /// (no property-testing library here, and <c>System.Random</c> is CA5394 even seeded).
    /// </summary>
    [Trait("Category", "Property")]
    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    [InlineData(29.9f)]
    [InlineData(30f)]
    [InlineData(30.1f)]
    [InlineData(1000f)]
    public void Allocated_total_never_exceeds_the_target_or_the_available_capacity(float targetKw)
    {
        (uint DeviceId, float CapacityKw)[] candidates = [(1u, 5f), (2u, 10f), (3u, 15f)];
        const float TotalCapacityKw = 30f;

        IReadOnlyList<Allocation> allocations = TargetAllocator.Allocate(candidates, targetKw);

        double allocatedKw = allocations.Sum(a => Math.Abs(a.SetpointKw));
        allocatedKw.ShouldBeLessThanOrEqualTo(Math.Max(0, targetKw));
        allocatedKw.ShouldBeLessThanOrEqualTo(TotalCapacityKw);
        allocatedKw.ShouldBe(Math.Min(Math.Max(0, targetKw), TotalCapacityKw), 1e-6);

        foreach (Allocation allocation in allocations)
        {
            float capacity = candidates.Single(c => c.DeviceId == allocation.DeviceId).CapacityKw;
            Math.Abs(allocation.SetpointKw).ShouldBeLessThanOrEqualTo(capacity, $"device {allocation.DeviceId}");
        }
    }
}
