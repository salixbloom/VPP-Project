// Vpp.Ingest: telemetry ingest (PLAN.md 0.6, 2.x).
// At 0.6 this is the stub that receives and logs what the sim publishes. It sees MQTT messages and
// protobuf bytes only - no simulation types - which is the point of the layering in PLAN.md 0.1.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ServiceDefaults;
using Vpp.Ingest;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("vpp-ingest");

builder.Services.AddSingleton<IngestState>();
builder.Services.AddHostedService<TelemetrySubscriber>();

WebApplication app = builder.Build();
app.MapDefaultEndpoints();

// What ingest has received. The end-to-end test asserts against this: with each service in its own
// process, a shared object is not observable, so the claim "a batch reached ingest" has to be
// readable over HTTP to be checkable at all.
app.MapGet("/stats", (IngestState state) => Results.Json(state.Snapshot()));

await app.RunAsync().ConfigureAwait(false);
