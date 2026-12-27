using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Vpp.Dispatch;
using Vpp.Eligibility;
using Vpp.Fleet;
using Vpp.Ingest.Storage;
using Vpp.Pooling;
using Vpp.Rules;

namespace Vpp.Ingest;

/// <summary>Every route Vpp.Ingest serves, apart from the default health endpoints.</summary>
internal static class IngestEndpoints
{
    internal static void MapIngestEndpoints(this WebApplication app)
    {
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

        // PLAN-phase2.md 2.8 (decision 0060): what the closed-loop driver has fired so far. Empty, not
        // missing, when nothing has fired - a caller should not need to know whether a schedule is
        // configured to ask about it.
        app.MapGet("/closed-loop", (ClosedLoopDriver driver, EventHistory history) =>
            Results.Json(driver.History.Select(firing => ClosedLoopFiringResponse.From(firing, history)).ToArray()));
        app.MapGet("/events", async (LiveEventService events, CancellationToken ct) =>
            Results.Json(await events.ReadAsync(ct).ConfigureAwait(false)));
        app.MapGet("/settlement-events", async (LiveEventService events, CancellationToken ct) =>
            Results.Json(await events.ReadSettlementAsync(ct).ConfigureAwait(false)));
    }
}
