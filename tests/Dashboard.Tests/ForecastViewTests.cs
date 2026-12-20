using Bunit;
using Dashboard.Components;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class ForecastViewTests : Bunit.BunitContext
{
    [Fact]
    public void States_plainly_that_no_live_forecaster_is_wired_rather_than_faking_data()
    {
        IRenderedComponent<ForecastView> component = Render<ForecastView>();

        component.Markup.ShouldContain("No live forecaster is wired yet");
    }
}
