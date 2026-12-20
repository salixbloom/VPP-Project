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
    public void Missing_stats_render_as_dashes_with_zero_lag()
    {
        IRenderedComponent<HealthView> component = Render<HealthView>();

        var values = component.FindAll("dd");
        values[0].TextContent.ShouldBe("-");
        values[1].TextContent.ShouldBe("-");
        values[2].TextContent.ShouldBe("-");
        values[3].TextContent.ShouldBe("0");
    }

    [Fact]
    public void Lag_is_published_batches_behind_ingest_batches()
    {
        IRenderedComponent<HealthView> component = Render<HealthView>(parameters => parameters
            .Add(p => p.IngestStats, new IngestStatsDto(10, 1000, []))
            .Add(p => p.PublishStats, new PublishStatsDto(14, 1400)));

        component.FindAll("dd")[3].TextContent.ShouldBe("4");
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
