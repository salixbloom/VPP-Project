// Vpp.Ingest: telemetry ingest (PLAN.md 0.6, 2.1).
// 0.6's throwaway stub proved the MQTT wiring; 2.1 (decision 0053) adds the real pipeline: a
// Channels-based path per stream (telemetry, meters - never mixed), batched writes to
// TimescaleDB, gap detection, backpressure. Still MQTT messages and protobuf bytes only - no
// simulation types - which is the point of the layering in PLAN.md 0.1.
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ServiceDefaults;
using Vpp.Fleet;
using Vpp.Ingest;
using Vpp.Ingest.Pipeline;
using Vpp.Ingest.Storage;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("vpp-ingest");

string telemetryDbConnectionString = builder.Configuration.GetConnectionString("telemetry")
    ?? throw new InvalidOperationException(
        "Missing ConnectionStrings:telemetry - the AppHost must reference the 'telemetry' database.");

// Created via factory, not as a bare instance, so the container - not this top-level script -
// owns disposal (CA2000: an instance handed to AddSingleton directly is never disposed, since the
// container assumes the caller who constructed it still owns it).
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(telemetryDbConnectionString));
builder.Services.AddSingleton<ITelemetryStore, TimescaleTelemetryStore>();
builder.Services.AddSingleton<IMeterStore, TimescaleMeterStore>();

// A fresh Meter instance per channel, same name - consistent with TelemetrySubscriber and
// MeterSubscriber, which each already do the same for their own counters. OpenTelemetry
// aggregates same-named meters rather than conflicting on them.
builder.Services.AddSingleton(_ =>
    new IngestChannel<DeviceReadingRow>(new Meter(TelemetryNames.VppMeter), "telemetry"));
builder.Services.AddSingleton(_ =>
    new IngestChannel<MeterIntervalRow>(new Meter(TelemetryNames.VppMeter), "meters"));

builder.Services.AddSingleton<IngestState>();

// PLAN-phase2.md 2.2 (decision 0054): what the VPP currently believes about every device.
builder.Services.AddSingleton<DeviceRegistry>();
builder.Services.AddSingleton<ClockTracker>();
builder.Services.AddSingleton<FleetState>();

builder.Services.AddHostedService<TelemetrySubscriber>();
builder.Services.AddHostedService<MeterSubscriber>();
builder.Services.AddHostedService<ClockSubscriber>();
builder.Services.AddHostedService<RegistrySubscriber>();
builder.Services.AddHostedService<TelemetryWriterService>();
builder.Services.AddHostedService<MeterWriterService>();

WebApplication app = builder.Build();
app.MapDefaultEndpoints();

// What ingest has received. The end-to-end test asserts against this: with each service in its own
// process, a shared object is not observable, so the claim "a batch reached ingest" has to be
// readable over HTTP to be checkable at all.
app.MapGet("/stats", (IngestState state) => Results.Json(state.Snapshot()));

// What fleet state believes right now, at the latest sim time the clock subscriber has seen.
app.MapGet("/fleet", (FleetState fleet, ClockTracker clock) =>
    Results.Json(fleet.AllSnapshots(clock.SimTimeSeconds)));

NpgsqlDataSource dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
await TimescaleSchema.EnsureCreatedAsync(dataSource, CancellationToken.None).ConfigureAwait(false);

// Seeds FleetState from what 2.1 already persisted, before any subscriber starts accepting live
// messages - decision 0054's restart rebuild. Ordered before app.RunAsync() (which is what starts
// every hosted service) so a live reading can never be overwritten by a stale rebuilt one.
await FleetStateRebuilder.RebuildAsync(
    dataSource, app.Services.GetRequiredService<FleetState>(), CancellationToken.None)
    .ConfigureAwait(false);

await app.RunAsync().ConfigureAwait(false);
