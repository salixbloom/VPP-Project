// Vpp.Ingest: telemetry ingest (PLAN.md 0.6, 2.1).
// 0.6's throwaway stub proved the MQTT wiring; 2.1 (decision 0053) adds the real pipeline: a
// Channels-based path per stream (telemetry, meters - never mixed), batched writes to
// TimescaleDB, gap detection, backpressure. Still MQTT messages and protobuf bytes only - no
// simulation types - which is the point of the layering in PLAN.md 0.1.
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ServiceDefaults;
using Vpp.Dispatch;
using Vpp.Eligibility;
using Vpp.Fleet;
using Vpp.Ingest;
using Vpp.Ingest.Pipeline;
using Vpp.Ingest.Storage;
using Vpp.Pooling;
using Vpp.Rules;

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

// PLAN-phase2.md 2.3/2.6 (decision 0055): enrollment-term enforcement and the minimal
// "deliver X kW" dispatcher that makes opt-out handling real.
builder.Services.AddSingleton<EventHistory>();
builder.Services.AddSingleton<Dispatcher>();

// PLAN-phase2.md 2.4 (decision 0056): continuous eligibility against the active rules profile.
// The real-world baseline, not the RtoBaaja2108 counterfactual, is the default - configurable the
// same way MQTT_BROKER_HOST is, for when a study needs the counterfactual live rather than only
// in Vpp.Rules.Tests.
builder.Services.AddSingleton(sp => sp.GetRequiredService<IConfiguration>()["RULES_PROFILE"] switch
{
    nameof(RulesProfile.RtoBaaja2108) => RulesProfile.RtoBaaja2108,
    _ => RulesProfile.SpokaneToday,
});
builder.Services.AddSingleton<EligibilityEngine>();

// PLAN-phase2.md 2.5 (decision 0057): per-circuit pools of eligible devices.
builder.Services.AddSingleton<CircuitConstraintTracker>();
builder.Services.AddSingleton<PoolingEngine>();

builder.Services.AddHostedService<TelemetrySubscriber>();
builder.Services.AddHostedService<MeterSubscriber>();
builder.Services.AddHostedService<ClockSubscriber>();
builder.Services.AddHostedService<RegistrySubscriber>();
builder.Services.AddHostedService<AckSubscriber>();
builder.Services.AddHostedService<ConstraintSubscriber>();

// Registered as itself too, not only as IHostedService: the /dispatch endpoint below resolves
// it directly to call DispatchAsync, and AddHostedService<T>() alone only makes T resolvable as
// IHostedService, not as T - the same singleton instance is reused for both roles.
builder.Services.AddSingleton<DispatchPublisherService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DispatchPublisherService>());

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

// PLAN-phase2.md 2.4: every device against the active rules profile, right now.
app.MapGet("/eligibility", (EligibilityEngine engine, ClockTracker clock, RulesProfile profile) =>
    Results.Json(engine.EvaluateAll(clock.SimTimeSeconds, profile)
        .Select(EligibilityResultResponse.From)
        .ToArray()));

// PLAN-phase2.md 2.5: every circuit's pool of eligible devices, right now.
app.MapGet("/pools", (PoolingEngine engine, ClockTracker clock, RulesProfile profile) =>
    Results.Json(engine.BuildPools(clock.SimTimeSeconds, profile)
        .Select(PoolResponse.From)
        .ToArray()));

// Decision 0055's scripted-test-driver surface: "deliver X kW" from outside the process, since
// there is no market (Phase 3) or dashboard (Phase 4) driver yet.
app.MapPost("/dispatch", async (
    DispatchRequest request, DispatchPublisherService dispatch, CancellationToken ct) =>
{
    IReadOnlyList<DispatchOutcome> outcomes = await dispatch.DispatchAsync(
        request.DeviceIds, request.SetpointKw, request.StartTimeSeconds, request.DurationSeconds, ct)
        .ConfigureAwait(false);

    return Results.Json(outcomes.Select(DispatchOutcomeResponse.From).ToArray());
});

// PLAN-phase2.md 2.6 (decision 0058): "deliver X kW from this circuit" - the pool, not the
// caller, names the devices. Refuses outright, without trying any device, when the circuit's
// pool is not poolable at all (constrained, an ineligible aggregation, or no eligible device).
app.MapPost("/dispatch/pool/{circuitId}", async (
    uint circuitId, DispatchTargetRequest request, PoolingEngine poolingEngine, ClockTracker clock,
    RulesProfile profile, DispatchPublisherService dispatch, CancellationToken ct) =>
{
    Pool? pool = poolingEngine.BuildPools(clock.SimTimeSeconds, profile)
        .Where(p => p.CircuitId == circuitId)
        .Select(p => (Pool?)p)
        .FirstOrDefault();

    if (pool is null)
    {
        return Results.Json(
            DispatchTargetResponse.Refused(circuitId, request.TargetKw, "NoEligibleDeviceOnCircuit"));
    }

    if (!pool.Value.IsPoolable)
    {
        string reason = pool.Value.CircuitConstrained ? "CircuitConstrained" : "AggregationIneligible";

        // PLAN-phase2.md 2.7 (decision 0059): "log every utility veto with its reason" - this is
        // the whole-pool veto, refused before any device was ever tried, distinct from the
        // per-device vetoes DispatchPublisherService logs for the POST /dispatch path.
        if (pool.Value.CircuitConstrained)
        {
            dispatch.LogPoolConstraintVeto(circuitId, request.TargetKw);
        }

        return Results.Json(DispatchTargetResponse.Refused(circuitId, request.TargetKw, reason));
    }

    DispatchTargetResult result = await dispatch.DispatchTargetAsync(
        pool.Value.DeviceIds, request.TargetKw, request.StartTimeSeconds, request.DurationSeconds, ct)
        .ConfigureAwait(false);

    return Results.Json(DispatchTargetResponse.From(circuitId, result));
});

NpgsqlDataSource dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
await TimescaleSchema.EnsureCreatedAsync(dataSource, CancellationToken.None).ConfigureAwait(false);

// Seeds FleetState from what 2.1 already persisted, before any subscriber starts accepting live
// messages - decision 0054's restart rebuild. Ordered before app.RunAsync() (which is what starts
// every hosted service) so a live reading can never be overwritten by a stale rebuilt one.
await FleetStateRebuilder.RebuildAsync(
    dataSource, app.Services.GetRequiredService<FleetState>(), CancellationToken.None)
    .ConfigureAwait(false);

await app.RunAsync().ConfigureAwait(false);
