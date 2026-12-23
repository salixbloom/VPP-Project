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
            .Add(p => p.Feed, new LiveEventFeedDto("RtoBaaja2108", 0, [])));

        component.Markup.ShouldContain("No events scheduled.");
        component.FindAll("table").Count.ShouldBe(0);
    }

    [Fact]
    public async Task Refused_firings_are_flagged_newest_first_and_details_open_on_request()
    {
        LiveEventDto[] firings =
        [
            new(1, 100, 50f, 300, "Measured", null, 48f, 32f, 4, 3, 4, 4, 2.5m, 30m),
            new(2, 300, 40f, 300, "Refused", "circuit constrained", null, null, 0, 0, 0, 0, null, null),
        ];

        IRenderedComponent<EventsView> component = Render<EventsView>(parameters => parameters
            .Add(p => p.Feed, new LiveEventFeedDto("RtoBaaja2108", 600, firings)));

        component.FindAll("tr.refused").Count.ShouldBe(1);

        var rows = component.FindAll("tbody tr");
        rows.Count.ShouldBe(2);
        rows[0].TextContent.ShouldContain("300");
        rows[1].TextContent.ShouldContain("100");
        rows[1].TextContent.ShouldContain("Measured · 60% of target");

        await component.InvokeAsync(() => component.Find("tr[data-event-start='100'] button").Click());
        string details = component.Find("tr.call-detail").TextContent;
        details.ShouldContain("32.0");
        details.ShouldContain("3 / 4");
        details.ShouldContain("2.50");
    }
}
