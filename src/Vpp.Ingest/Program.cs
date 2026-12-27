// Vpp.Ingest: telemetry ingest (PLAN.md 0.6, 2.1).
// 0.6's throwaway stub proved the MQTT wiring; 2.1 (decision 0053) adds the real pipeline: a
// Channels-based path per stream (telemetry, meters - never mixed), batched writes to
// TimescaleDB, gap detection, backpressure. Still MQTT messages and protobuf bytes only - no
// simulation types - which is the point of the layering in PLAN.md 0.1.
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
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

// Registered as itself too, not only as IHostedService: the /dispatch endpoint resolves
// it directly to call DispatchAsync, and AddHostedService<T>() alone only makes T resolvable as
// IHostedService, not as T - the same singleton instance is reused for both roles.
builder.Services.AddSingleton<DispatchPublisherService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DispatchPublisherService>());

builder.Services.AddHostedService<TelemetryWriterService>();
builder.Services.AddHostedService<MeterWriterService>();

WebApplication app = builder.Build();
app.MapDefaultEndpoints();
app.MapIngestEndpoints();

// Decision 0060: wired after Build(), once DI can construct the driver. Always hooked up, even
// with no schedule configured, because /market/calls can add entries later.
ClosedLoopDriver closedLoopDriver = app.Services.GetRequiredService<ClosedLoopDriver>();
app.Services.GetRequiredService<ClockTracker>().Advanced += closedLoopDriver.OnClockAdvanced;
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
