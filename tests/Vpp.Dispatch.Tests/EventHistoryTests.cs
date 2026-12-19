using Shouldly;
using Vpp.Dispatch;
using Xunit;

namespace Vpp.Dispatch.Tests;

[Trait("Category", "Unit")]
public sealed class EventHistoryTests
{
    [Fact]
    public void A_fresh_history_has_no_events_and_no_opt_outs()
    {
        EventHistory history = new();

        history.EventsOnSameDay(1, 0).ShouldBe(0);
        history.IsKnownOptedOut(1).ShouldBeFalse();
    }

    [Fact]
    public void Events_count_only_on_the_same_day_as_the_query()
    {
        EventHistory history = new();
        history.RecordIssued(1, startTimeSeconds: 0, durationSeconds: 60);
        history.RecordIssued(1, startTimeSeconds: 86_399, durationSeconds: 60); // same day, last second
        history.RecordIssued(1, startTimeSeconds: 86_400, durationSeconds: 60); // next day

        history.EventsOnSameDay(1, 0).ShouldBe(2);
        history.EventsOnSameDay(1, 86_400).ShouldBe(1);
        history.EventsOnSameDay(1, 172_800).ShouldBe(0); // a day with no events at all
    }

    [Fact]
    public void Devices_are_tracked_independently()
    {
        EventHistory history = new();
        history.RecordIssued(1, 0, 60);
        history.RecordIssued(2, 0, 60);
        history.RecordIssued(2, 10, 60);

        history.EventsOnSameDay(1, 0).ShouldBe(1);
        history.EventsOnSameDay(2, 0).ShouldBe(2);
    }

    [Fact]
    public void Opt_out_is_per_device()
    {
        EventHistory history = new();
        history.RecordOptOut(1, simTimeSeconds: 100);

        history.IsKnownOptedOut(1).ShouldBeTrue();
        history.IsKnownOptedOut(2).ShouldBeFalse();
    }
}
