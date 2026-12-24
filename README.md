# Spokane VPP

A C#/.NET simulation of a Spokane-scale city (~100,000 homes, scaling to 1,000,000) with
behind-the-meter devices (batteries, EVs, solar, heat pumps, water heaters), plus a virtual power
plant (VPP) server that pools those devices and sells grid services under BAAJA Section
2108-style rules, and an operator dashboard over the whole thing.

This is a private, non-commercial project. Full design and rationale live in `PLAN.md`,
`PLAN-phase2.md` and `docs/decisions/` — this file only covers getting it running.

## Status

| Phase | Scope | Status |
| --- | --- | --- |
| 0 — Foundations | Repo, orchestration, contracts, conventions, test infrastructure | Complete |
| 1 — Simulation | City, device physics, occupants, grid, comms, telemetry, event-driven engine | Complete |
| 2 — VPP server | Ingest, fleet state, eligibility, pooling, dispatch, utility constraints, closed loop | Complete |
| 3 — Market and money | Price engines, clearing, settlement, forecasting, bidding, the full loop | Model engines tested; live market host wiring pending |
| 4 — Dashboard | Blazor dashboard: live map, five views, replay, sim controls | Live map, controls, dispatch events, rolling availability forecast and capacity settlement implemented; broader market and replay work remains |
| 5 — Scale and studies | Large-scale runs, a study runner, headline studies | Not started |

See `PLAN.md` (Phases 0–1) and `PLAN-phase2.md` (Phases 2–5) for the checklist behind each row,
and `docs/decisions/` for the numbered decision records explaining non-obvious choices.

## Prerequisites

- **.NET SDK 11.0.100**, pinned exactly in `global.json` (`rollForward: disable`) — install that
  version; the build refuses to roll forward to a newer one.
- **Docker Desktop**, Linux containers, running. Required for: Aspire-orchestrated infrastructure
  (Mosquitto, TimescaleDB) when running the app, `Integration`/`EndToEnd` tests, and the `data/`
  pipelines. Not required for `Unit`/`Property`/`Architecture`/most other test categories.
- One-time, only if running `AppHost` via `dotnet run` (not needed under test harnesses):
  ```
  dotnet dev-certs https --trust
  ```

Never install non-.NET tooling on the host (no `pip`/`npm -g`/etc. for project tooling) — anything
else runs in a pinned container. See `AGENTS.md` "Toolchain policy."

## Build

```
dotnet restore SpokaneVpp.sln --locked-mode
dotnet build SpokaneVpp.sln
```

## Run

```
dotnet run --project src/AppHost
```

Brings up Mosquitto, TimescaleDB, `Sim.Host`, `Vpp.Ingest`, `Market.Sim` and `Dashboard` under
Aspire, and opens the **Aspire dashboard** (its own separate UI, not the project's `Dashboard`) in
your browser — its URL, including a login token, is printed to the console as
`dotnet run` starts.

### Viewing the fleet map

The operator dashboard — the Overview, the WebGL fleet map, Fleet/Events/Forecast/Money/Health views, replay,
and sim controls — is the `dashboard` resource:

1. In the Aspire dashboard's resource list, find `dashboard` and wait for its state to turn
   **Running**.
2. Click its endpoint URL (shown in the **Endpoints** column, or opened via the link icon) to open
   it in a new tab. This loads the dashboard's home page at `/`, on the **Overview** tab.

The bar at the top stays on every tab: the city's local time and weather, what the VPP is doing, and
"All good" or the problem that needs attention. The Overview shows the current or next VPP call, key
figures, power through the day with VPP calls shaded, and what is using and supplying power now. See
[decision 0081](docs/decisions/0081-operator-overview.md).

The default run registers two synthetic homes and publishes readings every two seconds.
The map remains visible beside or below the tabs, with color modes for net load, dispatch status, and circuit
stress. Select a circuit from the map or dropdown to zoom to that sector. Use the wheel or
zoom buttons to change magnification and drag to pan. Click a home to highlight its row in
the Fleet view and inspect its meter, transformer, and devices. Selecting a home from the
searchable Fleet list also highlights the map point. **Reset map** returns to the city overview.

The **Controls** tab shows command feedback and lets you pause/resume, choose preset or custom
speed, or inject an operational comms outage. **Replay** scrubs a stored window of past readings.
It also sets the sky: clear, thin cloud, broken cloud, or low, medium or high overcast. Clouds dim each home's solar as
their shadows cross it on the map. See [decision 0082](docs/decisions/0082-sky-conditions.md).

Select a circuit to see power moving: each home ripples outward while it sends power and inward
while it draws. Select a home to open its electric panel, with the grid, the VPP and every device
connected by moving dots. Gauges show what is using power now and where it comes from, for the
city, the circuit and the home. See [decision 0079](docs/decisions/0079-live-power-flow-views.md).

To start a configured city using a scenario file, pass its absolute path to AppHost.
`scenarios/medium-city-75k.json` is a checked-in default sized for exploring the dashboard: a
75,000-home synthetic city with default adoption rates, run for one simulated day as fast as
the host can publish. See `docs/scenarios.md` for the field reference and how to write your own.

```powershell
$env:SIM_SCENARIO_PATH = (Resolve-Path -LiteralPath scenarios/medium-city-75k.json).Path
dotnet run --project src/AppHost
```

### Testing the live Events, Forecast and Money tabs

From the repository root, run:

```powershell
.\scripts\run-dashboard-test.ps1
```

The script starts a 1,000-home city at 10x pace for 40 simulated minutes. It uses two
circuits of 593 and 407 homes on real Spokane parcels, one substation, seed 1, 24 °C and
450 W/m². Battery adoption (30%) and enrollment (80%) are deliberately higher in this
test city to exercise the wholesale counterfactual profile and its aggregation minimum.
Other device adoption rates use the normal synthetic defaults.

The test batteries start at 80% state of charge, above the usual reserve floor.
Two 200 kW, ten-minute capacity calls are scheduled at simulated seconds 600 and 1,200.
The Forecast view takes one-minute snapshots of poolable capacity and issues five-minute
P50/P90 forecasts from recent observations. The Events view shows scheduled calls, issued
and acknowledged power, meter coverage and actual demand reduction. The Money view settles
completed calls using synthetic test rates of $300/MW-day and $0.01/kW of delivery shortfall,
with an 80% customer share. These rates are scenario assumptions. No market-price data feed
is required. See [decision 0076](docs/decisions/0076-live-dashboard-views.md).

At simulated second 2,400 the run is complete. The dashboard says so, disables the simulation
controls and keeps the final state and Replay available. Restart the script to run again, or raise
`durationSeconds` in `scenarios/dashboard-test-1k.json` for a longer run.

`SIM_CITY_PATH` with an optional `SIM_GRID_PATH` also selects a loaded city. A configured
city supports unpaced execution, one-hour +8 °C heat spikes, and temporary weather changes.
Set a temperature offset, sunlight percentage, and duration in simulated minutes. Clear the
adjustment to return to the scenario's weather. For interactive exploration, choose a paced
speed before issuing commands. The map draws one point per
registered home, using the latest completed meter interval or a reported-device estimate
before metering becomes available. See `PLAN-phase2.md` for the remaining day-ahead forecast,
market-host and replay work.

## Test

Docker-free categories (`Unit`, `Property`, `Architecture`, and most others — matches CI's push
tier):

```
dotnet test SpokaneVpp.sln --configuration Release -- --filter-not-trait "Category=Integration" --filter-not-trait "Category=EndToEnd" --filter-not-trait "Category=Validation" --filter-not-trait "Category=Performance" --filter-not-trait "Category=Playwright" --filter-not-trait "Category=Load"
```

`Integration` and `EndToEnd` (need Docker running; CI runs these on PRs and on `develop`/`main`
pushes, sequentially — not combined, so the two don't fight for the runner):

```
dotnet test SpokaneVpp.sln --configuration Release -- --filter-trait "Category=EndToEnd"
dotnet test SpokaneVpp.sln --configuration Release -- --filter-trait "Category=Integration"
```

After building Release, run the browser and load checks with Chromium installed.

```powershell
pwsh tests/Dashboard.E2E.Tests/bin/Release/net11.0/playwright.ps1 install chromium
dotnet test --project tests/Dashboard.E2E.Tests/Dashboard.E2E.Tests.csproj --configuration Release --filter-trait Category=Playwright --filter-trait Category=Load
```

For the configured-city browser test to use a real city file, set
`VPP_DASHBOARD_CITY_PATH` to its absolute path before invoking that test method.

Format check (CI gates on this):

```
dotnet format SpokaneVpp.sln --verify-no-changes
```

xunit.v3 runs on Microsoft.Testing.Platform, so filters go after a bare `--` and use
`--filter-trait`/`--filter-not-trait`, not VSTest's `--filter`.

## Repository layout

| Area | Contents |
| --- | --- |
| `src/Sim.*` | The simulated city: `Sim.Core` (device physics, both engines), `Sim.CityBuilder`, `Sim.Grid`, `Sim.Weather`, `Sim.Host` (the process that runs and publishes a city) |
| `src/Vpp.*` | The VPP server's pure engines: `Vpp.Rules`, `Vpp.Ingest`, `Vpp.Fleet`, `Vpp.Eligibility`, `Vpp.Pooling`, `Vpp.Dispatch`, `Vpp.Market`, `Vpp.Settlement`, `Vpp.Forecast`, `Vpp.Bidding`, `Vpp.ClosedLoop` |
| `src/Market.Sim` | The market/settlement host |
| `src/Dashboard` | The Blazor Server operator dashboard |
| `src/Contracts` | Protobuf message schemas shared by every service |
| `src/AppHost`, `src/ServiceDefaults` | Aspire orchestration and shared service wiring (OpenTelemetry, health checks) |
| `tests/` | One xunit.v3 test project per `src/` project, plus `Architecture.Tests`, `Integration.Tests`, `EndToEnd.Tests`, `Tests.Shared` |
| `docs/decisions/` | Numbered, append-only decision records — the "why" behind non-obvious choices |
| `data/` | Real external data pipelines (Census, NREL ResStock, NOAA, NSRDB, PJM, EIA, Mid-C); see `data/README.md` |
| `scripts/` | Coverage, mutation testing, benchmark gates, and validation scripts used by CI and locally |
| `benchmarks/` | BenchmarkDotNet projects for step-kernel performance |

## Documentation map

- **`PLAN.md`** — what Phases 0–1 build and the project-wide testing strategy.
- **`PLAN-phase2.md`** — what Phases 2–5 build.
- **`AGENTS.md`** — how work on this repo proceeds: toolchain policy, hard invariants (sign
  conventions, units, determinism), branching and merge policy, testing obligations.
- **`docs/decisions/`** — one numbered Markdown file per non-trivial design decision.
- **`.agent/CONTINUITY.md`** — the living build log: what's been done, in what order, and why.
- **`data/README.md`** — how to fetch and rebuild the real source data.
