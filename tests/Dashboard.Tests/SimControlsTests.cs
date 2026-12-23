using System.Net;
using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class SimControlsTests : Bunit.BunitContext
{
    [Fact]
    public void Unknown_status_is_shown_when_no_status_is_available()
    {
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.OK, "{}")));

        IRenderedComponent<SimControls> component = Render<SimControls>();

        component.Markup.ShouldContain("unknown");
    }

    [Fact]
    public void Running_status_renders_the_speed_and_omits_comms_outage_when_none_is_active()
    {
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.OK, "{}")));

        IRenderedComponent<SimControls> component = Render<SimControls>(parameters => parameters
            .Add(p => p.Status, new SimControlStatusDto(Paused: false, CommsOutage: false, SpeedMultiplier: 1.0)));

        component.Markup.ShouldContain("Running");
        component.Markup.ShouldContain("1.0x");
        component.Markup.ShouldNotContain("· comms outage");
    }

    [Fact]
    public async Task Clicking_pause_posts_to_the_pause_endpoint_and_raises_on_changed()
    {
        var factory = new FakeHttpClientFactory(HttpStatusCode.OK, "{}");
        Services.AddSingleton(new BackendClient(factory));
        bool changed = false;

        IRenderedComponent<SimControls> component = Render<SimControls>(parameters => parameters
            .Add(p => p.Status, new SimControlStatusDto(Paused: false, CommsOutage: false, SpeedMultiplier: 1.0))
            .Add(p => p.OnChanged, () => changed = true));

        await component.InvokeAsync(() => component.Find("button").Click());

        factory.LastRequestedPath.ShouldBe("/control/pause");
        factory.LastRequestedMethod.ShouldBe(HttpMethod.Post);
        changed.ShouldBeTrue();
    }

    [Fact]
    public void Pause_button_is_disabled_once_already_paused()
    {
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.OK, "{}")));

        IRenderedComponent<SimControls> component = Render<SimControls>(parameters => parameters
            .Add(p => p.Status, new SimControlStatusDto(Paused: true, CommsOutage: false, SpeedMultiplier: 1.0)));

        component.Find("button").HasAttribute("disabled").ShouldBeTrue();
    }

    [Fact]
    public void Completed_run_is_reported_and_accepts_no_commands()
    {
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.OK, "{}")));

        IRenderedComponent<SimControls> component = Render<SimControls>(parameters => parameters
            .Add(p => p.Status, new SimControlStatusDto(Paused: false, CommsOutage: false, SpeedMultiplier: 10,
                HeatSpikeSupported: true, CompletedAtSeconds: 2400)));

        component.Markup.ShouldContain("Complete at sim second 2400");
        component.Markup.ShouldNotContain("Running");
        component.FindAll("button").ShouldAllBe(button => button.HasAttribute("disabled"));
    }

    [Fact]
    public async Task Failed_control_request_is_visible_to_the_operator()
    {
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.ServiceUnavailable, "{}")));
        IRenderedComponent<SimControls> component = Render<SimControls>();
        await component.InvokeAsync(() => component.Find("button").Click());
        component.Find("[role=status]").TextContent.ShouldContain("Command failed");
    }
}
