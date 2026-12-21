using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class ForecastViewTests : Bunit.BunitContext
{
    [Fact]
    public void Empty_forecast_waits_for_the_first_observation()
    {
        IRenderedComponent<ForecastView> component = Render<ForecastView>();

        component.Markup.ShouldContain("Waiting for the first live availability observation");
    }

    [Fact]
    public void Completed_forecast_displays_issued_estimates_and_error()
    {
        LiveForecastDto forecast = new("RtoBaaja2108", 480, 60, 300, 900,
        [
            new AvailabilitySeriesDto(0,
            [
                new(480, 80, 180, 100, 75, 3),
                new(780, null, 480, 85, 70, 8),
            ]),
        ]);
        IRenderedComponent<ForecastView> component = Render<ForecastView>(parameters => parameters.Add(p => p.Forecast, forecast));
        component.Find("tr[data-matched='true']").TextContent.ShouldContain("100.0");
        component.Find("tr[data-matched='true']").TextContent.ShouldContain("80.0");
        component.Markup.ShouldContain("20.0 kW");
    }
}
