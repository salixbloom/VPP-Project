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
builder.Services.AddHostedService<TelemetryPublisher>();

WebApplication app = builder.Build();
app.MapDefaultEndpoints();

// What the sim has published, including the trace ids. The end-to-end test compares these against
// what ingest reports, which is how "a trace spans sim publish -> ingest receive" is checked
// across two processes.
app.MapGet("/published", (PublishLog log) => Results.Json(log.Snapshot()));
app.MapGet("/publish-lag", (PublishLag lag) => Results.Json(lag.Snapshot()));

await app.RunAsync().ConfigureAwait(false);
