using System.Net;
using Bunit;
using Dashboard.Components.Pages;
using Dashboard.Services;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

/// <summary>
/// The dashboard's own layout: the fleet map stays visible regardless of which tab is active, and
/// exactly one of Overview/Fleet/Events/Forecast/Money/Health/Controls/Replay shows beside it at a time.
/// </summary>
[Trait("Category", "Unit")]
public sealed class HomeTests : Bunit.BunitContext
{
    public HomeTests()
    {
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.OK, "[]")));
        Services.AddSingleton(services => new CityMonitor(services.GetRequiredService<BackendClient>()));
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void Overview_tab_is_active_by_default_and_the_map_is_always_present()
    {
        IRenderedComponent<Home> component = Render<Home>();

        component.Markup.ShouldContain("aria-label=\"Map\"");
        component.Find("button.active").TextContent.Trim().ShouldBe("Overview");
        component.Markup.ShouldContain("aria-label=\"Overview\"");
        component.Markup.ShouldContain("aria-label=\"City status\"");
        component.Markup.ShouldNotContain("aria-label=\"Controls\"");
    }

    [Fact]
    public async Task Clicking_a_tab_switches_the_visible_view_without_hiding_the_map()
    {
        IRenderedComponent<Home> component = Render<Home>();

        await component.InvokeAsync(() => component.FindAll("button").First(b => b.TextContent.Trim() == "Controls").Click());

        component.Find("button.active").TextContent.Trim().ShouldBe("Controls");
        component.Markup.ShouldContain("aria-label=\"Controls\"");
        component.Markup.ShouldNotContain("aria-label=\"Overview\"");

        // The map remains outside the tabbed panel, so switching tabs must never remove it.
        component.Markup.ShouldContain("aria-label=\"Map\"");
    }

    [Fact]
    public async Task Every_tab_name_renders_its_own_section_when_selected()
    {
        IRenderedComponent<Home> component = Render<Home>();

        // Tab label -> the aria-label its view section actually renders (not always identical,
        // e.g. HealthView says "System health" and ForecastView says "Forecast vs actual").
        (string Tab, string SectionAriaLabel)[] tabs =
        [
            ("Overview", "Overview"),
            ("Fleet", "Fleet"),
            ("Events", "Events"),
            ("Forecast", "Forecast vs actual"),
            ("Money", "Money"),
            ("Health", "System health"),
            ("Controls", "Controls"),
            ("Replay", "Replay"),
            ("Settings", "Settings"),
        ];

        foreach ((string tab, string sectionAriaLabel) in tabs)
        {
            await component.InvokeAsync(() => component.FindAll("button").First(b => b.TextContent.Trim() == tab).Click());
            component.Markup.ShouldContain(
                $"aria-label=\"{sectionAriaLabel}\"", customMessage: $"clicking {tab} should show its own section");
        }
    }
}
