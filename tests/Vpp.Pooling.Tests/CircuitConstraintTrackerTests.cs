using Contracts.V1;
using Shouldly;
using Vpp.Pooling;
using Xunit;

namespace Vpp.Pooling.Tests;

[Trait("Category", "Unit")]
public sealed class CircuitConstraintTrackerTests
{
    [Fact]
    public void A_circuit_never_reported_is_not_constrained()
    {
        new CircuitConstraintTracker().IsConstrained(1).ShouldBeFalse();
    }

    [Fact]
    public void Recording_a_constrained_transition_is_reflected_immediately()
    {
        CircuitConstraintTracker tracker = new();

        tracker.Record(new GridConstraint { CircuitId = 1, Constrained = true, LoadingFraction = 1.1f });

        tracker.IsConstrained(1).ShouldBeTrue();
    }

    [Fact]
    public void A_leaving_transition_clears_the_constraint()
    {
        CircuitConstraintTracker tracker = new();
        tracker.Record(new GridConstraint { CircuitId = 1, Constrained = true });

        tracker.Record(new GridConstraint { CircuitId = 1, Constrained = false });

        tracker.IsConstrained(1).ShouldBeFalse();
    }

    [Fact]
    public void Circuits_are_tracked_independently()
    {
        CircuitConstraintTracker tracker = new();

        tracker.Record(new GridConstraint { CircuitId = 1, Constrained = true });

        tracker.IsConstrained(1).ShouldBeTrue();
        tracker.IsConstrained(2).ShouldBeFalse();
    }

    [Fact]
    public void Recording_a_null_constraint_throws()
    {
        Should.Throw<ArgumentNullException>(() => new CircuitConstraintTracker().Record(null!));
    }
}
