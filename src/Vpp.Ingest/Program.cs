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
builder.Services.AddSingleton(new IngestReadiness());
builder.Services.AddHealthChecks().AddCheck<IngestReadiness>("mqtt-subscriptions");

string telemetryDbConnectionString = builder.Configuration.GetConnectionString("telemetry")
    ?? throw new InvalidOperationException(
        "Missing ConnectionStrings:telemetry - the AppHost must reference the 'telemetry' database.");

// Created via factory, not as a bare instance, so the container - not this top-level script -
// owns disposal (CA2000: an instance handed to AddSingleton directly is never disposed, since the
// container assumes the caller who constructed it still owns it).
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(telemetryDbConnectionString));
builder.Services.AddSingleton<ITelemetryStore, TimescaleTelemetryStore>();
builder.Services.AddSingleton<IMeterStore, TimescaleMeterStore>();
builder.Services.AddSingleton<ITelemetryHistoryReader, TimescaleTelemetryHistoryReader>();
builder.Services.AddSingleton<IEventMeterReader, EventMeterReader>();
builder.Services.AddSingleton<LiveEventService>();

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
builder.Services.AddSingleton<HomeMapState>();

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
builder.Services.AddSingleton<LiveForecast>();

// Decision 0088: what is stored, not what the VPP sees.
builder.Services.AddSingleton(sp => new ReadingSelector(
    ReadingSelector.Parse(sp.GetRequiredService<IConfiguration>()["TELEMETRY_STORAGE"]),
    sp.GetRequiredService<DeviceRegistry>(), sp.GetRequiredService<CircuitConstraintTracker>()));
builder.Services.AddSingleton<MarketCandidates>();

// PLAN-phase2.md 2.8 (decision 0060): the scripted driver that actually closes the loop, issuing
// dispatch targets on a schedule read from a file. Opt-in: an unset path leaves every behaviour
// above exactly as it already was, the same "preserve prior behaviour" shape 2.7's own new
// parameters used.
string? dispatchSchedulePath = builder.Configuration["DISPATCH_SCHEDULE_PATH"];
builder.Services.AddSingleton(string.IsNullOrWhiteSpace(dispatchSchedulePath)
    ? new DispatchSchedule([]) : DispatchSchedule.Load(dispatchSchedulePath));
builder.Services.AddSingleton<ClosedLoopDriver>();

// Decision 0096: a utility's warning of a tight day, which the VPP charges and plans calls for. Opt-in as above.
builder.Services.AddSingleton<BatteryCallMeter>();
if (builder.Configuration["GRID_NOTICE_PATH"] is { Length: > 0 } noticePath)
{
    builder.Services.AddSingleton(GridNotice.Load(noticePath));
    builder.Services.AddSingleton<GridReliefService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<GridReliefService>());
}

builder.Services.AddSingleton(_ => new IngestProgressTracker());
builder.Services.AddHostedService<TelemetrySubscriber>();
builder.Services.AddHostedService<MeterSubscriber>();
builder.Services.AddHostedService<ClockSubscriber>();
builder.Services.AddHostedService<RegistrySubscriber>();
builder.Services.AddHostedService<AckSubscriber>();
builder.Services.AddHostedService<ConstraintSubscriber>();
builder.Services.AddHostedService<ProgressReporter>();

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

app.MapGet("/home-map", (uint? circuitId, DeviceRegistry registry, FleetState fleet, HomeMapState meters,
    CircuitConstraintTracker constraints, RulesProfile profile, ClockTracker clock) =>
    Results.Json(HomeMapProjection.Build(registry, fleet, meters, constraints, profile, clock.SimTimeSeconds, circuitId)));

app.MapGet("/power-mix", (uint? circuitId, DeviceRegistry registry, FleetState fleet, CircuitConstraintTracker constraints, ClockTracker clock) =>
    Results.Json(HomeMapProjection.Mix(registry, fleet, constraints, clock.SimTimeSeconds, circuitId)));

app.MapGet("/homes/{homeId}", (uint homeId, DeviceRegistry registry, FleetState fleet, HomeMapState meters,
    CircuitConstraintTracker constraints, RulesProfile profile, ClockTracker clock) =>
    HomeMapProjection.Describe(homeId, registry, fleet, meters, constraints, profile, clock.SimTimeSeconds) is { } detail
        ? Results.Json(detail) : Results.NotFound());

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
app.MapGet("/forecast", (LiveForecast forecast) => Results.Json(forecast.Snapshot()));
app.MapGet("/market/utility-candidates", (RulesProfile profile, MarketCandidates candidates) =>
    Results.Json(profile.WholesaleMarketAccess ? null : candidates.Read(300, includeMeteredLoad: false)));
app.MapGet("/market/candidates", (uint duration, bool? energyOnly, MarketCandidates candidates) =>
    duration is >= 300 and <= 86400 ? Results.Json(candidates.Read(duration, energyOnly == true)) : Results.BadRequest("Invalid duration."));
app.MapPost("/market/calls", (DispatchScheduleEntry entry, ClosedLoopDriver driver, ClockTracker clock) =>
    driver.TrySchedule(entry, clock.SimTimeSeconds) ? Results.Ok() : Results.Conflict("Invalid, late or overlapping call."));

// PLAN-phase2.md 4's replay view: every reading decision 0053 already stored durably, over a
// sim-time window - the first thing that reads device_readings back rather than only writing it.
app.MapGet("/history/range", async (ITelemetryHistoryReader reader, CancellationToken ct) =>
    Results.Json(await reader.ReadRangeAsync(ct).ConfigureAwait(false)));

app.MapGet("/history", async (
    long from, long to, ITelemetryHistoryReader reader, CancellationToken ct) =>
{
    IReadOnlyList<DeviceReadingRow> rows = await reader.ReadAsync(from, to, ct).ConfigureAwait(false);
    return Results.Json(rows.Select(HistoricalReadingResponse.From).ToArray());
});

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
// caller, names the devices. Decision 0060 moved the actual decision into
// DispatchPublisherService.DispatchToPoolAsync so this endpoint and ClosedLoopDriver cannot
// drift into checking "poolable" two different ways.
app.MapPost("/dispatch/pool/{circuitId}", async (
    uint circuitId, DispatchTargetRequest request, PoolingEngine poolingEngine, ClockTracker clock,
    RulesProfile profile, DispatchPublisherService dispatch, CancellationToken ct) =>
{
    PoolDispatchAttempt attempt = await dispatch.DispatchToPoolAsync(
        circuitId, request.TargetKw, request.StartTimeSeconds, request.DurationSeconds,
        poolingEngine, profile, clock.SimTimeSeconds, ct)
        .ConfigureAwait(false);

    return attempt.Attempted
        ? Results.Json(DispatchTargetResponse.From(circuitId, attempt.Result!.Value))
        : Results.Json(DispatchTargetResponse.Refused(circuitId, request.TargetKw, attempt.RefusalReason!));
});

app.MapPost("/dispatch/acknowledgements", (ulong[] commands, EventHistory history) =>
    Results.Json(commands.Distinct().Select(id => new { CommandId = id, Ack = history.FindAcknowledgement(id) })
        .Where(item => item.Ack.HasValue)));

// PLAN-phase2.md 2.8 (decision 0060): what the closed-loop driver has fired so far, if one is
// configured at all. Empty, not missing, when DISPATCH_SCHEDULE_PATH is unset - a caller should
// not need to know whether the feature is active to ask about it.
app.MapGet("/closed-loop", (IServiceProvider services, EventHistory history) =>
{
    ClosedLoopDriver? driver = services.GetService<ClosedLoopDriver>();
    return Results.Json(driver is null
        ? []
        : driver.History.Select(firing => ClosedLoopFiringResponse.From(firing, history)).ToArray());
});
app.MapGet("/events", async (LiveEventService events, CancellationToken ct) =>
    Results.Json(await events.ReadAsync(ct).ConfigureAwait(false)));
app.MapGet("/settlement-events", async (LiveEventService events, CancellationToken ct) =>
    Results.Json(await events.ReadSettlementAsync(ct).ConfigureAwait(false)));

// Decision 0060: wired after Build() so the driver is only hooked up once DI has actually
// constructed it - subscribing a not-yet-built driver's method would be impossible anyway, but
// doing this here keeps the "is a schedule configured at all" check in one place rather than two.
if (app.Services.GetService<ClosedLoopDriver>() is { } closedLoopDriver)
{
    app.Services.GetRequiredService<ClockTracker>().Advanced += closedLoopDriver.OnClockAdvanced;
}
app.Services.GetRequiredService<ClockTracker>().Advanced += app.Services.GetRequiredService<LiveForecast>().OnClockAdvanced;

NpgsqlDataSource dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
await TimescaleSchema.EnsureCreatedAsync(dataSource, CancellationToken.None).ConfigureAwait(false);

// Seeds FleetState from what 2.1 already persisted, before any subscriber starts accepting live
// messages - decision 0054's restart rebuild. Ordered before app.RunAsync() (which is what starts
// every hosted service) so a live reading can never be overwritten by a stale rebuilt one.
await FleetStateRebuilder.RebuildAsync(
    dataSource, app.Services.GetRequiredService<FleetState>(), CancellationToken.None)
    .ConfigureAwait(false);

await app.RunAsync().ConfigureAwait(false);
