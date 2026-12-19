using Shouldly;
using Vpp.Ingest.Pipeline;
using Xunit;

namespace Vpp.Ingest.Tests;

/// <summary>
/// <see cref="GapDetector"/> is pure and Docker-free (<c>AGENTS.md</c>'s boundary rule), so every
/// scenario in PLAN-phase2.md 2.1's "gap detection flags missing, duplicate, and out-of-order
/// sequence numbers correctly" is exercised here without a broker or database.
/// </summary>
[Trait("Category", "Unit")]
public sealed class GapDetectorTests
{
    [Fact]
    public void The_first_sequence_seen_for_a_circuit_is_normal()
    {
        GapDetector detector = new();

        detector.Observe(circuitId: 1, sequence: 1, out ulong missing).ShouldBe(SequenceOutcome.Normal);
        missing.ShouldBe(0ul);
    }

    [Fact]
    public void Consecutive_sequences_are_normal()
    {
        GapDetector detector = new();
        detector.Observe(1, 1, out _);

        detector.Observe(1, 2, out ulong missing).ShouldBe(SequenceOutcome.Normal);
        missing.ShouldBe(0ul);

        detector.Observe(1, 3, out missing).ShouldBe(SequenceOutcome.Normal);
        missing.ShouldBe(0ul);
    }

    [Theory]
    [InlineData(1, 2, 0)]   // 1 -> 2 is consecutive; the gap starts at 2 -> N
    [InlineData(1, 5, 3)]   // 2, 3, 4 missing
    [InlineData(10, 11, 0)]
    [InlineData(10, 100, 89)]
    public void A_forward_jump_reports_exactly_how_many_sequences_were_skipped(
        ulong first, ulong next, ulong expectedMissing)
    {
        GapDetector detector = new();
        detector.Observe(1, first, out _);

        SequenceOutcome outcome = detector.Observe(1, next, out ulong missing);

        if (expectedMissing == 0)
        {
            outcome.ShouldBe(SequenceOutcome.Normal);
        }
        else
        {
            outcome.ShouldBe(SequenceOutcome.Gap);
        }

        missing.ShouldBe(expectedMissing);
    }

    [Fact]
    public void A_gap_then_the_backfilled_sequences_arriving_late_are_out_of_order_not_duplicates()
    {
        GapDetector detector = new();
        detector.Observe(1, 1, out _);
        detector.Observe(1, 5, out _).ShouldBe(SequenceOutcome.Gap); // 2, 3, 4 missing

        detector.Observe(1, 2, out ulong missing).ShouldBe(SequenceOutcome.OutOfOrder);
        missing.ShouldBe(0ul);
        detector.Observe(1, 3, out _).ShouldBe(SequenceOutcome.OutOfOrder);
        detector.Observe(1, 4, out _).ShouldBe(SequenceOutcome.OutOfOrder);
    }

    [Fact]
    public void The_same_sequence_delivered_twice_is_a_duplicate()
    {
        GapDetector detector = new();
        detector.Observe(1, 1, out _);
        detector.Observe(1, 2, out _);

        detector.Observe(1, 2, out ulong missing).ShouldBe(SequenceOutcome.Duplicate);
        missing.ShouldBe(0ul);
    }

    [Fact]
    public void A_late_arrival_recorded_once_then_repeated_is_out_of_order_then_duplicate()
    {
        GapDetector detector = new();
        detector.Observe(1, 1, out _);
        detector.Observe(1, 5, out _); // gap: 2,3,4 missing

        detector.Observe(1, 3, out _).ShouldBe(SequenceOutcome.OutOfOrder);
        detector.Observe(1, 3, out _).ShouldBe(SequenceOutcome.Duplicate);
    }

    [Fact]
    public void The_very_first_sequence_repeated_is_a_duplicate()
    {
        GapDetector detector = new();
        detector.Observe(1, 1, out _);

        detector.Observe(1, 1, out ulong missing).ShouldBe(SequenceOutcome.Duplicate);
        missing.ShouldBe(0ul);
    }

    [Fact]
    public void Circuits_are_tracked_independently()
    {
        GapDetector detector = new();
        detector.Observe(1, 1, out _);
        detector.Observe(1, 2, out _);

        // Circuit 2 has never been seen, so sequence 2 here is its first - Normal, not a gap,
        // even though circuit 1 is already past it.
        detector.Observe(2, 2, out ulong missing).ShouldBe(SequenceOutcome.Normal);
        missing.ShouldBe(0ul);
    }

    [Fact]
    public void A_duplicate_of_the_very_first_sequence_after_many_advances_outside_the_window_is_reported_out_of_order()
    {
        // Documents the deliberate approximation in GapDetector's HistoryWindow: a repeat older
        // than the retained window is indistinguishable from a first-time late arrival. This is
        // acceptable for an observability signal (decision 0053) - correctness still comes from
        // the database's ON CONFLICT DO NOTHING - but the behaviour must be pinned down, not left
        // to accident.
        GapDetector detector = new();
        detector.Observe(1, 1, out _);
        for (ulong s = 2; s <= 5000; s++)
        {
            detector.Observe(1, s, out _);
        }

        detector.Observe(1, 1, out ulong missing).ShouldBe(SequenceOutcome.OutOfOrder);
        missing.ShouldBe(0ul);
    }
}
