using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Settlement.Tests;

/// <summary>PLAN-phase2.md 3.3: "events fire on the configured trigger."</summary>
[Trait("Category", "Unit")]
public sealed class PeakEventDetectorTests
{
    [Fact]
    public void No_event_fires_while_loading_stays_below_the_threshold()
    {
        PeakEventDetector detector = new(loadingFractionThreshold: 0.9f);

        detector.Observe(0, 0.5f);
        detector.Observe(60, 0.7f);
        detector.Observe(120, 0.89f);

        detector.Events.ShouldBeEmpty();
        detector.InEvent.ShouldBeFalse();
    }

    [Fact]
    public void Crossing_the_threshold_opens_an_event_and_dropping_below_it_closes_one()
    {
        PeakEventDetector detector = new(0.9f);

        detector.Observe(0, 0.5f);
        detector.Observe(60, 0.95f);
        detector.InEvent.ShouldBeTrue("still above threshold - the event has not closed yet");
        detector.Events.ShouldBeEmpty("not closed yet, so not yet reported");

        detector.Observe(180, 0.85f);

        detector.InEvent.ShouldBeFalse();
        detector.Events.ShouldBe([new PeakEvent(60, 180)]);
    }

    [Fact]
    public void Exactly_at_the_threshold_counts_as_crossing_it()
    {
        PeakEventDetector detector = new(0.9f);

        detector.Observe(0, 0.9f);

        detector.InEvent.ShouldBeTrue();
    }

    [Fact]
    public void Multiple_separate_events_are_each_reported()
    {
        PeakEventDetector detector = new(0.9f);

        detector.Observe(0, 0.95f);
        detector.Observe(60, 0.5f);
        detector.Observe(120, 0.95f);
        detector.Observe(180, 0.5f);

        detector.Events.ShouldBe([new PeakEvent(0, 60), new PeakEvent(120, 180)]);
    }

    [Fact]
    public void An_event_still_in_progress_at_the_last_sample_is_never_reported()
    {
        PeakEventDetector detector = new(0.9f);

        detector.Observe(0, 0.95f);

        detector.Events.ShouldBeEmpty();
        detector.InEvent.ShouldBeTrue();
    }

    [Fact]
    public void A_negative_threshold_is_rejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PeakEventDetector(-0.1f));
    }
}
