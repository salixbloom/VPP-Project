using System.Net;
using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class ReplayControlsTests : Bunit.BunitContext
{
    [Fact]
    public async Task Loading_an_empty_window_shows_the_empty_state()
    {
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.OK, "[]")));

        IRenderedComponent<ReplayControls> component = Render<ReplayControls>();
        await component.InvokeAsync(() => component.Find("button").Click());

        component.Markup.ShouldContain("No readings stored for that window.");
    }

    [Fact]
    public async Task Loading_readings_shows_a_scrubber_over_the_first_reading()
    {
        const string Json = """
            [
                {"DeviceId":1,"CircuitId":5,"SimTimeSeconds":100,"PowerKw":3.25,"StateOfChargeFraction":0.5},
                {"DeviceId":1,"CircuitId":5,"SimTimeSeconds":200,"PowerKw":4.0,"StateOfChargeFraction":0.6}
            ]
            """;
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.OK, Json)));

        IRenderedComponent<ReplayControls> component = Render<ReplayControls>();
        await component.InvokeAsync(() => component.Find("button").Click());

        component.Markup.ShouldContain("2 readings");
        component.Markup.ShouldContain("Sim time 100");
        component.FindAll("input[type=range]").Count.ShouldBe(1);
        await component.Find("input[type=range]").InputAsync(new() { Value = "1" });
        component.Markup.ShouldContain("Sim time 200");
    }

    [Fact]
    public async Task A_failed_history_request_is_distinguishable_from_an_empty_window()
    {
        Services.AddSingleton(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.ServiceUnavailable, "[]")));
        IRenderedComponent<ReplayControls> component = Render<ReplayControls>();
        await component.InvokeAsync(() => component.Find("button").Click());
        component.Markup.ShouldContain("Could not load stored readings.");
    }
}
