using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class HealthViewTests : Bunit.BunitContext
{
    [Fact]
    public void Missing_stats_render_as_dashes()
    {
        IRenderedComponent<HealthView> component = Render<HealthView>();

        var values = component.FindAll("dd");
        values[0].TextContent.ShouldBe("-");
        values[1].TextContent.ShouldBe("-");
        values[2].TextContent.ShouldBe("-");
        values[3].TextContent.ShouldBe("-");
        values[6].TextContent.ShouldBe("-");
    }

    [Fact]
    public void Published_batch_difference_and_broker_lag_are_displayed_separately()
    {
        IRenderedComponent<HealthView> component = Render<HealthView>(parameters => parameters
            .Add(p => p.IngestStats, new IngestStatsDto(10, 1000, []))
            .Add(p => p.PublishStats, new PublishStatsDto(14, 1400))
            .Add(p => p.PublishLag, new PublishLagDto(3, 0.25, 0.1, 0.5))
            .Add(p => p.BatchesPerSecond, 10)
            .Add(p => p.ReadingsPerSecond, 120));

        var values = component.FindAll("dd");
        values[3].TextContent.ShouldBe("4");
        values[4].TextContent.ShouldBe("10.0");
        values[5].TextContent.ShouldBe("120.0");
        values[6].TextContent.ShouldBe("3");
        values[7].TextContent.ShouldBe("0.25");
        values[9].TextContent.ShouldBe("0.50");
    }

    [Fact]
    public void Lag_never_goes_negative_when_ingest_is_ahead()
    {
        IRenderedComponent<HealthView> component = Render<HealthView>(parameters => parameters
            .Add(p => p.IngestStats, new IngestStatsDto(10, 1000, []))
            .Add(p => p.PublishStats, new PublishStatsDto(4, 400)));

        component.FindAll("dd")[3].TextContent.ShouldBe("0");
    }
}
