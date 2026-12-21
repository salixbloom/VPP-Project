using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class EventsViewTests : Bunit.BunitContext
{
    [Fact]
    public void No_firings_shows_the_empty_state()
    {
        IRenderedComponent<EventsView> component = Render<EventsView>(parameters => parameters
            .Add(p => p.Firings, []));

        component.Markup.ShouldContain("No closed-loop events fired yet.");
        component.FindAll("table").Count.ShouldBe(0);
    }

    [Fact]
    public void Refused_firings_are_flagged_and_rows_are_ordered_newest_first()
    {
        ClosedLoopFiringDto[] firings =
        [
            new ClosedLoopFiringDto(1, TriggerSimTimeSeconds: 100, TargetKw: 50f, DurationSeconds: 60, Attempted: true, RefusalReason: null, AchievedKw: 48f, AcceptedKw: 32f, IssuedCount: 4, AcknowledgedCount: 3),
            new ClosedLoopFiringDto(2, TriggerSimTimeSeconds: 300, TargetKw: 40f, DurationSeconds: 60, Attempted: false, RefusalReason: "circuit constrained", AchievedKw: null),
        ];

        IRenderedComponent<EventsView> component = Render<EventsView>(parameters => parameters
            .Add(p => p.Firings, firings));

        component.FindAll("tr.refused").Count.ShouldBe(1);

        var rows = component.FindAll("tbody tr");
        rows.Count.ShouldBe(2);
        rows[0].TextContent.ShouldContain("300");
        rows[1].TextContent.ShouldContain("100");
        rows[1].TextContent.ShouldContain("32.0");
        rows[1].TextContent.ShouldContain("3 / 4");
    }
}
