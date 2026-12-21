// Sim.Host: clock, scenario runner and publisher (PLAN.md 0.5, 1.12).
// A configured city publishes real simulator output. The Phase 0 fixture uses the stub so
// the pipeline can be proven end to end before the engine exists.
//
// A web host rather than a plain worker: PLAN.md 0.6's end-to-end test waits for health before it
// asserts anything, and Aspire's resource readiness uses the same endpoints.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ServiceDefaults;
using Sim.Host;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("sim-host");
builder.Services.AddSingleton<PublishLog>();
builder.Services.AddSingleton(new PublishLag(TimeProvider.System));
builder.Services.AddSingleton<SimulationMetrics>();
builder.Services.AddSingleton<SimControlState>();
builder.Services.AddHostedService<TelemetryPublisher>();

WebApplication app = builder.Build();
app.MapDefaultEndpoints();

// What the sim has published, including the trace ids. The end-to-end test compares these against
// what ingest reports, which is how "a trace spans sim publish -> ingest receive" is checked
// across two processes.
app.MapGet("/published", (PublishLog log) => Results.Json(log.Snapshot()));
app.MapGet("/publish-lag", (PublishLag lag) => Results.Json(lag.Snapshot()));

// PLAN-phase2.md 4's dashboard controls.
app.MapPost("/control/pause", (SimControlState control) => { control.Pause(); return Results.Ok(); });
app.MapPost("/control/resume", (SimControlState control) => { control.Resume(); return Results.Ok(); });
app.MapPost("/control/speed", (double multiplier, SimControlState control) =>
{
    try
    {
        control.SetSpeed(multiplier);
        return Results.Ok();
    }
    catch (ArgumentOutOfRangeException exception)
    {
        return Results.BadRequest(exception.Message);
    }
});
app.MapPost("/control/comms-outage/start", (SimControlState control) => { control.StartCommsOutage(); return Results.Ok(); });
app.MapPost("/control/comms-outage/end", (SimControlState control) => { control.EndCommsOutage(); return Results.Ok(); });
app.MapPost("/control/heat-spike", (SimControlState control) => control.RequestHeatSpike()
    ? Results.Ok()
    : Results.BadRequest("Heat spike requires a configured city."));
app.MapPost("/control/weather", (float deltaC, float solarMultiplier, long durationSeconds, SimControlState control) =>
{
    WeatherAdjustment adjustment = new(deltaC, solarMultiplier, durationSeconds);
    return adjustment.IsValid && control.RequestWeather(adjustment)
        ? Results.Ok()
        : Results.BadRequest("Requires a configured city, temperature delta -30 to +30 °C, sunlight factor 0 to 1, and duration 1 to 86400 seconds.");
});
app.MapPost("/control/weather/clear", (SimControlState control) => control.RequestWeather(WeatherAdjustment.Clear)
    ? Results.Ok() : Results.BadRequest("Requires a configured city."));
app.MapPost("/control/unpaced", (SimControlState control) => control.SetUnpaced()
    ? Results.Ok() : Results.BadRequest("Unpaced mode requires a configured city."));
app.MapGet("/control", (SimControlState control) => Results.Json(
    new
    {
        control.Paused,
        control.CommsOutage,
        control.SpeedMultiplier,
        control.HeatSpikeSupported,
        control.HeatSpikePending,
        control.HeatSpikeEndSeconds,
        control.Weather
    }));

await app.RunAsync().ConfigureAwait(false);
