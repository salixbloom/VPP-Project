# 0069. The dashboard as an HTTP-polling operator view with a synthetic WebGL map

Status: Accepted
Date: 2026-12-20

## Context

`PLAN-phase2.md` Phase 4 asks for a Blazor dashboard: a SignalR hub with server-side
downsampling, a WebGL map of every home colored by net load/dispatch status/circuit stress, five
named views (Fleet, Events, Forecast vs actual, Money, System health), replay of a stored run, and
controls to pause, change speed, and inject an event (heat spike, comms outage). Two open
questions shaped everything else: what the map actually draws positions on, and how the dashboard
reaches the three backends' live state at all.

## Decision

**The map is a synthetic circuit/device grid rendered in plain WebGL2 - not MapLibre or deck.gl
on a real basemap.** Checked directly, not assumed: neither `Sim.CityBuilder`, `Sim.Core.Cities`,
nor any of the `data/*.py` pipelines (decisions 0057, 0061, 0064's own real-data sourcing) has ever
recorded a home's latitude or longitude. A basemap library needs real coordinates to mean
anything; drawing synthetic positions on top of one would visually claim real Spokane geography
that does not exist in this solution, which is exactly the fabrication this project has refused
everywhere else. `SyntheticLayout.PositionOf` places every device by its circuit's rank and its
own rank within that circuit - nested grids, deterministic, with a 10% inset so adjacent circuits'
points never visually merge - and nothing it draws is presented as a real address.

**The dashboard reads each backend's own HTTP endpoints; it is not another MQTT subscriber.**
`Vpp.Ingest`, `Market.Sim`, and `Sim.Host` already expose typed HTTP surfaces (fleet, pools,
eligibility, closed-loop history, ingest/publish stats, the new ledger and history readers below).
Subscribing to the bus directly would duplicate state every one of those services already holds
and reconciles; `BackendClient` just asks for it. Aspire's own `services:<name>:http:0` config key
is read directly rather than through `Microsoft.Extensions.ServiceDiscovery` - there are exactly
three fixed, known names to reach, and nothing here resolves a logical name dynamically, so the
extra package buys nothing.

**Server-side downsampling means a two-timer broadcast, not reliance on Blazor Server's own
circuit.** Blazor Server's diffing already handles ordinary component re-render at a sensible
rate; the WebGL map is a JS-side, high-frequency consumer that must bypass that entirely, which is
what the plan's own wording ("SignalR hub with server-side downsampling") is actually asking for.
`MapBroadcastService` runs a fast internal poll loop (500 ms, against the backends) and a separate,
fixed-rate broadcast loop (1 s, to every connected client) concurrently; the poll rate and the
number of connected dashboards both vary independently of what clients actually receive, and one
poller serves every client rather than each client re-polling the backends itself.

**Two new narrow read endpoints, one per service that previously had none: `Vpp.Ingest`
`GET /history` and `Market.Sim` `GET /ledger`.** Replay needs raw historical readings, which
`ITelemetryHistoryReader`/`TimescaleTelemetryHistoryReader` read back from `device_readings` for
the first time in this solution - everything built through Phase 3 only ever wrote that table.
The ledger reader is deliberately a separate interface, `ISettlementLedgerReader`, from
`ISettlementLedger` (decision 0066): that interface's whole design point is exposing nothing but
`AppendAsync`, and a read path belongs on its own interface rather than widening the write one.

**`Sim.Host` gained an actual control surface, `SimControlState`, rather than the dashboard
faking control locally.** Pause/resume, start/end a comms outage, and set a speed multiplier are
plain `volatile` reads and writes - every operation touches exactly one value, so no lock is
needed. `TelemetryPublisher.PublishStubAsync` checks `Paused` before computing anything (nothing
advances at all) and checks `CommsOutage` after computing a batch but before publishing it (sim
time and the sequence counter still advance; nothing reaches the broker) - a real comms-outage
model that exercises decision 0060's closed-loop catch-up for free once publishing resumes, not a
new mechanism of its own.

**Only comms outage and pause/speed are real controls; "heat spike" is not implemented.** PLAN's
own example event list is "heat spike, comms outage." A comms outage maps directly onto an
existing, real failure mode this solution already models (dropped publishes); a heat spike would
mean injecting a live weather perturbation into a running simulation, which no existing surface
supports touching after a run has started (`Sim.Weather`'s inputs are fixed at scenario build
time). Building that live-injection surface is a distinct increment, not a dashboard concern, and
is named here rather than silently only wiring the easier of the two.

**bUnit and the `SyntheticLayout` unit tests are built; Playwright, the Integration "injected
events" test, and the Load test are handled unevenly, each decided on its own merits rather than
uniformly deferred.** `Dashboard.Tests` (new, first use of `bunit` in this solution) renders every
view component for both normal and edge-case data (empty fleet, all devices stale, missing
health stats) and drives `SimControls`/`ReplayControls` against a real `BackendClient` whose
`IHttpClientFactory` is swapped for a recording `HttpMessageHandler` double - no mocking library,
consistent with this project's "real over mocked" stance elsewhere (Testcontainers over fakes).
`SyntheticLayoutTests` checks determinism, the unit-square bound, and that distinct circuits and
devices never collide.

The Integration test for "injected events take effect in the sim at the right sim time"
**is built**, against `TelemetryPublisher`'s real stub loop and a real broker
(`SimControlIntegrationTests`) - and it had to solve a real tension with `AGENTS.md`'s "no
wall-clock time in tests" rule: `PublishStubAsync` paces itself with a real `Task.Delay` and no
injectable clock (built that way for Phase 0.6's end-to-end demo, before any control surface
existed to pause it). The test never asserts on elapsed time itself; pause and a comms outage are
told apart by their effect on *content* - the next delivered batch's sequence number is exactly
one higher after a pause, several higher after an outage - with a short real wait used only as
unavoidable staging to let the production loop's own real-time pacing do something observable.

Playwright (100,000-home WebGL responsiveness; replay and controls against a live browser) and
the Load test (several open dashboards don't slow ingest or dispatch) **are deferred, not
attempted.** Both need the full Aspire stack running with a city at real scale and, for Playwright,
a live browser driver; disproportionate to add on top of everything else in this increment, the
same call decision 0068 made for 3.7's live-host wiring. `MapBroadcastService`'s own design (one
poller, a fixed broadcast to `Clients.All`, not one poll per client) is what would make the Load
test's claim true, but that design choice is not the same as having measured it.

## Consequences

- A live weather-injection surface ("heat spike") and the Playwright/Load tests are the natural
  next increments if Phase 4 is revisited, now that every other named deliverable is built.
- `Vpp.Forecast.AvailabilityForecaster` (decision 0064) is still not wired to anything live, so
  `ForecastView` states that plainly rather than fabricating a forecast line - the same deferred
  status every pure Phase 3 engine not yet given a live host is already in.
- `BackendClient` and `MapBroadcastService` are internal, as CA1515 wants for an application
  assembly; `Dashboard.Tests` reaches them through a scoped `InternalsVisibleTo`, the same pattern
  every other test project in this solution already uses rather than making production types
  public purely for testing.

**Update 2026-12-27:** `SyntheticLayout` only forwarded to `Contracts.CityLayout`, so callers now use that directly.
