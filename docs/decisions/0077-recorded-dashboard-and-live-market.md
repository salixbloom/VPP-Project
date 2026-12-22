# 0077 — Recorded dashboard projections and live market calls

## Context

Phase 4 requires the operator views to work both live and in replay and to retain
dispatch and ingest throughput under several simultaneous dashboards. Decision 0076
connected Events, Forecast and Money to the live pipeline with scripted capacity
calls. The underlying Phase 3 bid, clearing and settlement functions were already
tested independently.

## Decision

- The dashboard records compressed, immutable projections in the telemetry
  database, independent of connected browsers. Sampling is approximately every
  300 simulation seconds. Each frame contains the map, fleet and eligibility,
  pools, events, forecast observations, ledger, health and control status.
  Each source is sampled through its normal service endpoint and therefore has
  its own observation time. A frame is an observed operator projection, and
  does not represent an atomic physical checkpoint.
- The replay selector lists observed frames and the same presentation components
  display recorded data. Live map messages cannot overwrite the selected frame.
  Recorded controls describe historical status. The existing stored-device
  reading scrubber remains available for finer-grained telemetry.
- Fleet and Forecast display the active service in each rules profile. The
  SpokaneToday projection uses enrolled, current batteries able to sustain a
  five-minute utility event and reports the available quantity and eligible IDs.
- Aspire's telemetry database is isolated to one run. Its normal container
  lifecycle applies to recorded frames just as it does to readings and money.
  The archive survives dashboard reconnects inside that run.
- The live market host is opt-in through `LIVE_MARKET_PRODUCT` for
  `Capacity`, `DayAheadEnergy`, `Reserves` or `UtilityEvent`. The default
  unconfigured market and existing scripted schedules continue to work.
  The selected product uses existing bidder/clearing/settlement functions for
  RtoBaaja2108, or the existing utility peak-event payment for SpokaneToday.
  The host observes the live five-minute availability forecast and checks
  duration-bounded, eligible device capacity. It schedules future, meter-aligned
  dispatch calls and rechecks dispatchability when they come due.
  The planner rebuilds duration-specific candidates on a new simulated forecast,
  keeping whole-fleet scans bounded when simulation time advances slowly.
- The synthetic prices are configurable. Defaults are $300/MW-day capacity,
  $80/MWh day-ahead, $20/MWh reserves, $100/MWh real-time deviation and
  $0.50/kWh utility payment. Default safety margin is 15%, limit 200 kW per
  call and two calls per run. The day-ahead and reserve modes use hourly calls,
  drawing on current duration-specific availability and the short-horizon
  forecast. A weather/day-type forecast, historical/anchored price trajectory
  and multi-product year study are further work for Phase 5.
- Homes with PV are treated as net-metered for synthetic energy-market
  eligibility and payment. This implements the existing net-metering rule
  conservatively in the absence of per-home tariff enrollment data.
- Unallocated wholesale awards are settled with zero delivery, and the
  associated revenue/shortfall is recorded against the VPP using device ID zero
  and a circuit-qualified service. This prevents actual dispatch shortfalls
  from disappearing from the ledger. Customer/VPP splits use existing exact
  decimal arithmetic.
- The load test compares five bursts of two simultaneous 300 kW circuit
  requests before and during five actual interactive dashboard pages. Each
  burst issues at least 120 commands, each command must receive an
  acknowledgement, and accepted capacity must total at least 590 kW out of
  600 kW. Median published-command and acknowledged-command throughput and ingest batch
  throughput must both retain at least 70% of baseline, consistent with the
  existing load acceptance tolerance.

## Running and verification

The default `Phase4LiveTests` fixture uses the 1,000-home testing configuration.
The same test accepts `VPP_PHASE4_SPOKANE_CITY` pointing at the generated city
file with its sibling grid CSV. `VPP_PHASE4_PRODUCT` selects the live market
product. The test uses real Aspire-managed Mosquitto and TimescaleDB,
and browser-rendered WebGL and Blazor Server views.

```powershell
dotnet test tests/Dashboard.E2E.Tests/Dashboard.E2E.Tests.csproj -c Release -- --filter-class '*Phase4LiveTests'
dotnet test tests/Dashboard.E2E.Tests/Dashboard.E2E.Tests.csproj -c Release -- --filter-class '*DispatchLoadTests'
```

The validated 97,446-home city's adoption and enrollment rates produced no
poolable wholesale circuit in the observed initial 375 sim seconds. Circuit 147,
the strongest observed candidate, reported 92.62 kW against the unchanged
100 kW aggregation minimum (96.37 kW at an earlier observation). The full-city
positive dispatch test therefore uses SpokaneToday utility events on the same
city, while RtoBaaja2108 wholesale calls use the higher-adoption 1,000-home
counterfactual. This is also an important baseline observation for the Phase 5
market-access and battery-adoption study.

## Verification

The final 2026-12-22 host run passed locked restore, the Release build with
zero warnings or errors, the format gate, and the Docker-disabled core suite
(1,003 passed, one deliberate golden-regeneration skip). The local Docker
integration suite passed 38/38 and the EndToEnd suite passed 3/3.

The browser runs used the actual broker, simulator, ingest, market and database.

| Scenario | Award / accepted | Command and meter coverage | Measured reduction | Recorded frames |
| --- | ---: | ---: | ---: | --- |
| 1,000 homes, RtoBaaja2108 capacity | 170 / 170 kW | 36/36 and 36/36 | 164.01 kW, 13.67 kWh | 343 s and 962 s |
| 1,000 homes, RtoBaaja2108 day-ahead energy | 170 / 170 kW | 36/36 and 36/36 | 138.39 kW, 138.39 kWh | 3,551 s and 7,340 s |
| 1,000 homes, RtoBaaja2108 reserves | 170 / 170 kW | 34/34 and 34/34 | 151.07 kW, 151.07 kWh | 3,559 s and 7,426 s |
| 97,446 homes, SpokaneToday utility event | 2.50 / 2.50 kW | 1/1 and 1/1 | 1.74 kW, 0.1451 kWh | 343 s and 982 s |

The final full-city browser run recorded all 97,446 map points as measured,
1,557 matched forecast points, the $0.07257 utility ledger and a pre-event empty
ledger. All six recorded panels rendered, the selected map time matched the
archive, and leaving Replay restored the live map. An earlier full-city run
had a 64.69 kW utility call with 16/16 acknowledgements and meters, 55.47 kW
measured and $2.31134 customer payment, but failed the backward-scrub assertion
while the large previous frame was still loading. The final rerun passed after
adding a loading state, cancellation/version guards and an exact frame wait.
The live planner acts on the observations available at each decision and its
call quantities therefore vary among live paced runs.

The initial five-browser, single-circuit load comparison measured:

| Metric | Baseline | Five dashboards | Retained |
| --- | ---: | ---: | ---: |
| Ingest batches/s | 9.854 | 9.738 | 98.8% |
| Acknowledged commands/s | 5.110 | 5.109 | 99.97% |
| Published commands/s | 10,186 | 16,477 | 161.8% |

All three met the 70% acceptance floor locally. The first hosted browser CI
run after the package fix passed nine tests but measured publication throughput
at 3,169 commands/s against a 4,609 commands/s baseline (68.8%). The initial
three 100 kW single-circuit batches could complete in milliseconds, making
their median sensitive to request and scheduler jitter. The revised test uses
five larger, concurrent bursts across both circuits, retains the identical
70% floor, and asserts a minimum command count and accepted total.

The revised local comparison experienced the following rates:

| Metric | Baseline | Five dashboards | Retained |
| --- | ---: | ---: | ---: |
| Ingest batches/s | 9.196 | 9.042 | 98.3% |
| Acknowledged commands/s | 27.961 | 27.051 | 96.7% |
| Published commands/s | 8,038 | 10,119 | 125.9% |

All original gates passed against the larger workload.

Artifacts, logs and browser screenshots
are written under the ignored `artifacts/phase4-acceptance` directory.

On 2026-12-22, the first PR CI attempt failed locked restore because its
updated NuGet audit identified Aspire's transitive YamlDotNet 18.1.0 in
[GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h).
AppHost explicitly pins the published patched
[18.1.2 package](https://www.nuget.org/packages/YamlDotNet/18.1.2) under central
package management. The three affected lock files resolve 18.1.2. The audit
gate remains enabled.
