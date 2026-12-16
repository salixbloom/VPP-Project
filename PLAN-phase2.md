# Spokane VPP — Plan: Phases 2–5

This plan assumes everything in [PLAN.md](PLAN.md) (Phase 0 and Phase 1) is complete: a deterministic, validated, tested simulation of a Spokane-scale city that publishes per-device telemetry and meter data, at up to 1,000,000 homes.

This document covers:

- **Phase 2 — VPP core:** the server that tracks the fleet, checks eligibility, builds pools and dispatches devices, in a closed loop with the sim.
- **Phase 3 — Forecasting, market and settlement:** availability forecasts, the market sim and price engines, the bid optimizer and the settlement ledger.
- **Phase 4 — Dashboard:** live and replay views of the whole system.
- **Phase 5 — Scale proof and studies:** full-loop scale runs and the headline studies.

The testing strategy, rules and tooling in PLAN.md apply here unchanged. This plan adds the test categories the new phases need.

---

## Decisions carried into these phases

### Market framing: counterfactual "Spokane in an RTO", compared against "Spokane today"

The project runs the same city under two **rules profiles**:

| Profile | What it models |
|---|---|
| `SpokaneToday` | Spokane's real situation: no RTO, no wholesale market access for home devices. The utility runs its own VPP program to reduce its own peaks and pays customers per event. |
| `RtoBaaja2108` | Counterfactual: Spokane inside a PJM-style RTO, with BAAJA Section 2108 market access for behind-the-meter aggregations (energy, capacity, ancillary services). |

The **value of market access** is the difference between the two, with the city, weather, homes and devices held constant. That comparison is the project's headline result.

### PJM as the model RTO

BAAJA's market access covers energy, capacity and ancillary services. PJM has all three, the most complete public data, a real winter-stress history (Winter Storm Elliott, December 2022) and Capacity Performance penalties that make over-promising expensive. CAISO (no centralized capacity market) and ERCOT (no capacity market, mostly outside FERC jurisdiction) don't fit.

### BAAJA status

BAAJA was signed into law on December 3, 2026. The rules in this plan follow analysis of the September 30, 2026 draft of Section 2108. Step 2.0 checks them against the enacted text before anything is built on them.

### Price engines

The market sim takes prices from a pluggable `IPriceEngine`. The VPP never knows which engine it's facing.

| Engine | Source | Use |
|---|---|---|
| `HistoricalReplay` | PJM prices exactly as they happened | Baseline "normal year" revenue; checking the market sim against published prices |
| `AnalogEvents` | PJM prices from comparable stress events, aligned to Spokane events (e.g. Spokane Jan 2024 ↔ Winter Storm Elliott) | Stress scenarios |
| `SupplyCurve` | PJM's fitted load-to-price relationship, driven by a synthetic regional load that responds to Spokane weather | Coherent extreme-weather studies |
| `NorthwestAnchored` | Daily on-peak price level from Mid-C (EIA/ICE) × hourly and 5-minute shape and market structure from PJM | Headline studies: RTO-style prices on the days Spokane was actually stressed |
| `WeimRealTime` | CAISO OASIS 5-minute real-time prices for Avista's area (where available, roughly 2022 onward) | Real local prices for the real-time energy component |

### Data sources

| Source | Used for |
|---|---|
| EIA-861 (annual, by utility) | Calibration: average residential kWh per customer, retail rate (sets net-metering value) |
| EIA-930 (hourly, Avista balancing area) | Validation of city load shape (already in Phase 1) |
| EIA wholesale data (ICE Mid-C, daily on-peak) | Daily price level for `NorthwestAnchored` |
| CAISO OASIS (WEIM) | 5-minute real-time prices in Avista's area |
| PJM Data Miner | Day-ahead and real-time prices, ancillary service prices, capacity auction results, sample regulation signals |
| NOAA / NREL NSRDB | Weather and irradiance (already in Phase 1) |

Raw downloaded data is never committed to the repo. Check each source's redistribution terms; ICE data is republished by EIA with permission.

---

## Testing additions

Everything in PLAN.md's testing strategy still applies. These phases add:

### New test categories

| Category | What it proves | When it runs |
|---|---|---|
| `Oracle` | The VPP's beliefs (available kW, device states, delivered energy) match the sim's ground truth within tolerance | Every PR (small), nightly (full city) |
| `Chaos` | With the fault layer turned up, the VPP degrades gracefully and never over-promises or violates owner terms | Every PR (small), nightly (heavy) |
| `Regulatory` | Each modeled rule behaves as written; every test names the rule and section it encodes | Every push |
| `Financial` | Money is conserved and ledgers reconcile exactly | Every push |
| `Backtest` | Forecasts and bids, replayed against what actually happened in the sim, stay within accuracy targets | Nightly |
| `MarketOracle` | `HistoricalReplay` clearing and prices match PJM's published values for the same intervals | Nightly |
| `ClosedLoop` | Fixed-seed scenarios through sim → VPP → market → settlement give the recorded outcomes | Every PR (short), nightly (long) |
| `UI` | Dashboard components render and behave correctly | Every PR |
| `Load` | The server meets throughput and latency targets under NBomber load | Nightly |
| `Soak` | A simulated year at speed runs with stable memory and no drift | Weekly |
| `Study` | Study outputs are reproducible and stay within recorded bands across seeds | Nightly |

### Additional tooling

| Purpose | Tool |
|---|---|
| Blazor component tests | bUnit |
| Browser end-to-end and accessibility | Playwright (with axe accessibility checks) |
| Server load testing | NBomber |
| Optimizer | Google OR-Tools |
| Forecasting (only if it beats the baseline) | ML.NET |

### Additional rules

- **Money is `decimal`, never `double`.** Prices, payments, penalties and ledger amounts all use `decimal`. A `double` anywhere in a money path fails code review, and an analyzer rule enforces it.
- **Every regulatory rule is configuration, not code.** Thresholds and eligibility rules live in a versioned `RulesProfile`. Each rule's tests reference the section of the law or the RTO rule they encode, so when the rules change, the failing tests show exactly what's affected.
- **The VPP never reads sim internals.** It sees only `Contracts` messages. Oracle tests are the only code allowed to compare VPP state with sim state, and an architecture test enforces this.
- **The ledger is append-only.** Corrections are new entries, never edits. Tests assert that no code path updates or deletes a ledger row.
- **Every study result is reproducible** from a study ID plus a commit hash.

---

## Phase 2 — VPP core

Goal: a VPP server that operates the simulated fleet in a closed loop: tracking state, checking eligibility, building pools and dispatching devices. No markets yet; dispatch targets come from a scripted test driver.

### 2.0 Rules: verify and encode

- [~] Read the enacted text of Section 2108 and compare it with the draft-based rules below. Record any differences in a decision record. **Comparison done and recorded in [0052](docs/decisions/0052-enacted-baaja-2108.md); the statute text itself was NOT read.** `congress.gov` returned HTTP 403 and the bill exceeds 1,400 pages, so the three differences rest on two independent law-firm analyses of the enacted law that agree - a cross-check, not the primary source `AGENTS.md` prefers. **Three differences found:** a 5 MW facility ceiling was added; "brought *online* within 15 minutes" became "*deliver electricity* within 15 minutes"; the market-practice prohibitions take effect 18 months after enactment. The middle one is a change in what the rule tests, not a constant.
- [x] `RulesProfile` configuration type, versioned, with profiles `SpokaneToday` and `RtoBaaja2108`. (`src/Vpp.Rules`. Every threshold is a field, so no evaluator hard-codes 5 kW or 100 kW; `Version` is part of the audit trail 3.7 requires.)
- [x] `RtoBaaja2108` encodes (subject to the check above):
  - Eligible facility: storage, fuel cell, generator or "other resource"; behind a retail meter; online within 15 minutes; dispatchable on signal; rated at 5 kW or more; metering and telemetry sufficient to dispatch and settle it.
  - Eligible aggregation: two or more eligible facilities totalling 100 kW or more.
  - Markets: energy, capacity, ancillary services; capacity participation can't be conditioned on energy participation.
  - No double compensation: no payment from both a wholesale market and a state program for the same service in the same interval.
  - Utility duties: interconnect, allow exports, accept market telemetry; may only block dispatch for safety or reliability.
- [x] Config flags for open interpretations: whether smart thermostats count as an "other resource"; whether standalone solar counts. (Plus a third the enacted text forced: `DeliveryTest`, the permissive-or-strict reading of "deliver electricity", chosen permissive per 0052. All three are swept by 5.4.)

**Eligibility is now state-dependent, which the draft's test was not.** Under "brought online" it was a property of a device's nameplate; under "deliver electricity" it depends on what the device can do right now, so a device can be eligible at 14:00 and ineligible at 14:05 unchanged. 2.4's reason codes therefore separate `BelowMinimumRating` (permanent for that device) from `NothingDeliverableRightNow` (this instant only), and a stale snapshot is never read as deliverable. See [0052](docs/decisions/0052-enacted-baaja-2108.md).

**Tests (`Regulatory`):**
- [x] Table-driven tests for every eligibility rule, at, just below and just above each threshold (4.99 kW, 5 kW, 5.01 kW; 99.9 kW, 100 kW aggregations; 14:59 and 15:00 response times). (Plus 4,999.99 / 5,000 / 5,000.01 kW for the enacted ceiling, and the 1-vs-2 facility count separately from the 100 kW total so neither masks the other.)
- [x] Each test names the rule section it encodes. (Carried in the theory data, so a failure reads as the rule that broke rather than a number that moved.)
- [x] Unit: profiles load and validate; an invalid profile fails with a clear error. (Seven invalid profiles, each asserting the message fragment that names the fault.)
- [x] Unit: toggling the thermostat flag changes eligibility for thermostats and nothing else. (Both halves; same isolation test for the solar flag, since a flag with collateral effects would make 5.4's sweep uninterpretable.)

**Verified by probe, not just by passing:** removing the 5 MW ceiling fails 2 tests, removing the staleness guard fails 2, collapsing the strict delivery reading into the permissive one fails 1, and disabling the interconnection duty fails 2 - so these tests discriminate rather than merely agree with the code. 65 tests (56 `Regulatory`, 9 `Unit`), all green; `Regulatory` runs in the push tier, which is exclusion-based, so no CI change was needed.

**One modelling gap, stated rather than hidden:** the statute's "fuel cell" and "generator" categories have no representation, because `Contracts.V1.DeviceKind` carries no such kinds - the Phase 1 fleet is residential and has none. Adding either device means adding a registry kind *and* a row in `FacilityEligibility`; until then an eligibility answer for a fuel cell is unrepresentable rather than wrong.

### 2.1 Ingest

- [ ] MQTT subscriber → `System.Threading.Channels` pipeline → TimescaleDB, with batched writes.
- [ ] Sequence-gap detection per region; gaps are logged, counted and exposed as metrics.
- [ ] Separate paths for operational telemetry (`TelemetryBatch`) and settlement data (`MeterInterval`).
- [ ] Backpressure: bounded channels; when full, the system reports lag rather than dropping data silently.

**Tests:**
- [ ] Unit: gap detection flags missing, duplicate and out-of-order sequence numbers correctly.
- [ ] Property: for any interleaving of batches, every reading is stored exactly once.
- [ ] Integration: end to end through real Mosquitto and TimescaleDB containers.
- [ ] Integration: with the database deliberately slowed, lag is reported and no data is lost.
- [ ] `Load`: sustained ingest at the target messages-per-second for 100,000 and 1,000,000 homes.

### 2.2 Fleet state model

- [ ] In-memory state per device: last known reading, timestamp, freshness and confidence.
- [ ] Confidence decays as readings age: a quiet device fades from "available" to "unknown", never stays frozen at its last value.
- [ ] Per-device-type decay settings (a battery's state goes stale more slowly than an occupied home's thermostat).
- [ ] Rebuild from TimescaleDB on restart.

**Tests:**
- [ ] Unit: confidence decays on schedule and resets on a fresh reading.
- [ ] Property: availability estimates never exceed device ratings, whatever readings arrive.
- [ ] Unit: restart rebuilds identical state from stored data.
- [ ] `Oracle`: estimated available kW per pool stays within a set tolerance of the sim's true available kW, in normal running and during communications outages.

### 2.3 Device registry and enrollment

- [ ] Registry built from `DeviceInfo` messages: device type, ratings, location in the grid hierarchy, enrollment terms.
- [ ] Enrollment terms enforced as hard constraints: battery reserve floor, comfort band, EV departure deadline, opt-out state.
- [ ] Opt-out and override handling: the VPP stops using a device immediately and records the event.

**Tests:**
- [ ] Property (`Chaos` variant too): across thousands of generated scenarios, no dispatch command ever violates an owner's enrollment terms.
- [ ] Unit: an opt-out mid-event removes the device from all active and future dispatches.
- [ ] Unit: registry updates (new device, changed rating) propagate to eligibility and pools.

### 2.4 Eligibility engine

- [ ] Evaluates every device against the active `RulesProfile`, continuously, as state and freshness change.
- [ ] Records why a device is or isn't eligible (reason codes), for the dashboard and for audit.

**Tests:**
- [ ] `Regulatory`: every rule exercised through the engine, not just the config.
- [ ] Property: eligibility is a pure function of (device state, freshness, rules profile); same inputs, same answer.
- [ ] Unit: a device going stale loses eligibility at the configured point and regains it on fresh telemetry.
- [ ] Unit: every ineligible device has at least one reason code.

### 2.5 Pooling

- [ ] Group eligible devices into pools of 100 kW or more, respecting circuit limits and active `GridConstraint` messages.
- [ ] Rebalance pools as devices join, drop out or go stale; keep pools stable when possible (don't reshuffle on every reading).
- [ ] Flag pools at risk of falling below 100 kW.

**Tests:**
- [ ] Property: every pool meets the aggregation minimum; no device is in two pools; only eligible devices are pooled.
- [ ] Property: no pool's dispatchable capacity on a constrained circuit exceeds that circuit's headroom.
- [ ] Unit: losing devices that push a pool below 100 kW triggers a rebalance or an at-risk flag.
- [ ] Metamorphic: adding eligible devices never reduces total pooled capacity.
- [ ] `Chaos`: under heavy dropout, pools stay valid at every checkpoint.

### 2.6 Dispatcher (rule-based)

- [ ] Input: "deliver X kW from pool P for T minutes" (from a scripted test driver in Phase 2; from the market in Phase 3).
- [ ] Split the target across devices by availability, state of charge, comfort headroom and response time.
- [ ] Track acknowledgements and telemetry; fill shortfalls from reserve devices; release devices when the event ends.
- [ ] Ramp coordination so the pool doesn't overshoot.

**Tests:**
- [ ] Unit: allocations sum to the target (when capacity allows) and respect every device's limits.
- [ ] Unit: a rejected or partially accepted command triggers backfill from reserve devices.
- [ ] Property: total commanded power never exceeds pool capacity or circuit headroom.
- [ ] `Oracle`: delivered power, measured at the circuit totals in the sim, matches the target within tolerance.
- [ ] `Chaos`: with vendor quirks and dropouts turned up, delivery shortfall stays within a set bound and is reported accurately.

### 2.7 Utility constraints

- [ ] Respect `GridConstraint` messages: no dispatch that worsens a constrained circuit.
- [ ] Log every utility veto with its reason (for later checks on whether vetoes were limited to safety and reliability).

**Tests:**
- [ ] Unit: dispatch on a constrained circuit is reduced or rerouted to other circuits in the pool.
- [ ] `Oracle`: no transformer or circuit in the sim exceeds its rating because of VPP dispatch.

### 2.8 Closed loop

- [ ] Wire sim → ingest → state → eligibility → pools → dispatcher → `DispatchCommand` → sim, all through Aspire.
- [ ] Scripted test driver issues dispatch targets on a schedule or from scenario files.

**Tests:**
- [ ] `ClosedLoop`: fixed-seed scenarios (a normal day, a peak event, a communications outage mid-event) produce the recorded outcomes.
- [ ] `EndToEnd`: the full Aspire app runs a short scenario and every component reports healthy.
- [ ] Determinism: the same closed-loop scenario and seed give identical results across runs.

### Phase 2 done when

- [ ] Rules are verified against the enacted Section 2108 text and encoded in versioned profiles.
- [ ] The VPP operates the full Spokane fleet in a closed loop with the sim.
- [ ] Oracle tests show belief accuracy and delivery accuracy within targets.
- [ ] Chaos tests pass with zero enrollment-term violations and no over-promising.
- [ ] All Phase 2 tests green in CI.

---

## Phase 3 — Forecasting, market and settlement

Goal: the VPP forecasts what it can reliably deliver, bids into a PJM-style market sim, gets dispatched, and settles every interval correctly, under both rules profiles.

### 3.1 Data acquisition

- [ ] Download scripts for PJM Data Miner, EIA wholesale (Mid-C), CAISO OASIS (WEIM) and EIA-861.
- [ ] Normalize into one internal price format (product, location, interval start, interval length, price as `decimal`) stored in TimescaleDB.
- [ ] Raw data git-ignored; processed datasets reproducible from scripts.

**Tests:**
- [ ] Unit: parsers handle each source's real format, including missing intervals, daylight-saving transitions and price caps (Verify snapshots of parsed samples).
- [ ] Property: normalized series have no gaps or overlaps within their stated coverage.
- [ ] Unit: daylight-saving days have the correct number of intervals.
- [ ] Determinism: same raw files → identical processed datasets.

### 3.2 Price engines

- [ ] `IPriceEngine` interface: prices for each product and interval, plus stress flags (emergency / Performance Assessment Interval).
- [ ] Implementations: `HistoricalReplay`, `AnalogEvents`, `SupplyCurve`, `NorthwestAnchored`, `WeimRealTime`.
- [ ] `SupplyCurve`: fit PJM's load-to-price relationship from history; drive it with a synthetic regional load that responds to Spokane weather.
- [ ] `NorthwestAnchored`: scale PJM hourly and 5-minute shapes so each day's on-peak average matches Mid-C's daily on-peak price.

**Tests:**
- [ ] `MarketOracle`: `HistoricalReplay` returns PJM's published prices exactly.
- [ ] Unit: `NorthwestAnchored` daily on-peak averages equal Mid-C's values for every day.
- [ ] Unit: `AnalogEvents` maps each configured Spokane event to its PJM analog window.
- [ ] Property: `SupplyCurve` prices are non-decreasing in load.
- [ ] Unit: `SupplyCurve` fit reproduces historical prices within a set error on held-out data.
- [ ] Metamorphic: run the same scenario under each engine; when an engine produces scarcer prices, the VPP's bids and dispatch shift in the expected direction.

### 3.3 Market sim

- [ ] Products (`RtoBaaja2108` profile):
  - Day-ahead energy (hourly)
  - Real-time energy (5-minute)
  - Capacity (annual commitment, with Capacity Performance-style penalties during Performance Assessment Intervals)
  - Regulation (using PJM sample regulation signals)
  - Synchronized reserves
- [ ] Spokane is a price-taker: bids are accepted or rejected against engine prices; the VPP's bids don't move prices.
- [ ] Awards, dispatch instructions, regulation signals and performance measurement.
- [ ] Settlement statements per product per interval, including shortfall penalties.
- [ ] `SpokaneToday` profile: no wholesale market; the utility calls peak events and pays customers a per-event incentive.
- [ ] New contracts: `Bid`, `Award`, `DispatchInstruction`, `RegulationSignal`, `PerformanceEvent`, `SettlementStatement`.

**Tests:**
- [ ] `Contract`: new messages round-trip and pass backward-compatibility checks.
- [ ] Unit: bids below or above the clearing price are accepted or rejected correctly for each product.
- [ ] `Regulatory`: capacity participation never requires energy participation under `RtoBaaja2108`.
- [ ] Unit: shortfall during a Performance Assessment Interval produces the configured penalty.
- [ ] Unit: regulation performance score is computed correctly against known signal/response pairs.
- [ ] Property: the market sim never awards more than was bid.
- [ ] `Financial`: settlement statements reconcile exactly with awards and measured delivery.

### 3.4 State programs simulator

Needed to create real double-compensation situations.

- [ ] Simulated net metering (credits exports at the retail rate from EIA-861).
- [ ] Simulated utility demand-response program with its own events and payments.
- [ ] Enrollment of devices in programs, configurable per scenario.

**Tests:**
- [ ] Unit: net-metering credits match exports × rate.
- [ ] Unit: program payments follow the program's rules.
- [ ] `Financial`: program payments reconcile with program events.

### 3.5 Availability forecasting

- [ ] Forecast, per pool and per hour for the next day, how much each service the fleet can reliably deliver.
- [ ] Quantile forecasts (e.g. P50 and P90), not single numbers. Commitments are made at a conservative quantile.
- [ ] Baseline: statistical model using weather, time of day, day type, state of charge and historical override/opt-out rates.
- [ ] ML.NET models only if they beat the baseline in backtests.

**Tests:**
- [ ] `Backtest`: forecast vs what the sim actually could deliver, over a full simulated year; error and calibration within targets.
- [ ] `Backtest`: the P90 forecast is exceeded about 90% of the time (calibration check).
- [ ] Metamorphic: forecasts never increase when devices go offline or weather gets more extreme in the direction that reduces flexibility.
- [ ] Unit: forecasts respect hard limits (never exceed total rated capacity of eligible devices).
- [ ] Any ML model must beat the baseline on the same backtest before it can be enabled.

### 3.6 Bid optimizer

- [ ] OR-Tools model choosing bid quantities across products and hours.
- [ ] Constraints: state-of-charge trajectories, comfort bands, EV deadlines, circuit headroom, forecast quantiles.
- [ ] Objective: expected revenue minus expected shortfall penalties.
- [ ] Rule-based fallback if the solver fails or times out.

**Tests:**
- [ ] Unit: on small hand-built cases, the optimizer finds the known best answer.
- [ ] Property: every solution satisfies every constraint (checked independently of the solver).
- [ ] Metamorphic: higher prices for a product never reduce the quantity bid into it, all else equal.
- [ ] Metamorphic: higher penalty rates never increase committed capacity.
- [ ] Unit: solver timeout triggers the fallback, and the fallback's output is valid.
- [ ] Performance: solve time for the full Spokane fleet stays under the market's bidding deadline.

### 3.7 Settlement ledger

- [ ] Append-only ledger: per device, per service, per interval, in `decimal`.
- [ ] Built from `MeterInterval` data (not operational telemetry).
- [ ] Revenue sharing between the VPP and each customer, per configured terms.
- [ ] Double-compensation exclusion: wholesale quantities already compensated by a state program for the same service and interval are excluded.
- [ ] Certification report: which state programs paid each facility, and confirmation that no double compensation was kept.
- [ ] Annual public report.
- [ ] Audit trail linking every ledger entry to its source data, award and rule version.

**Tests:**
- [ ] `Financial`: money conservation, every interval: market payments in = customer payments + VPP share + penalties, exactly, in `decimal`.
- [ ] `Regulatory`: the bill's example — a battery credited at retail for energy can still earn wholesale capacity and ancillary revenue, but not wholesale energy revenue.
- [ ] Property: across generated enrollments and events, no device ever receives wholesale and state-program payment for the same service in the same interval.
- [ ] Unit: no code path updates or deletes ledger rows (architecture test plus database permissions).
- [ ] Golden: a fixed scenario produces an identical ledger, entry by entry.
- [ ] Unit: the certification report matches the ledger exactly.
- [ ] Integration: ledger survives a restart mid-interval without duplicate or missing entries.

### 3.8 Closed loop with markets

- [ ] Full loop: sim → VPP (forecast → optimizer → bids) → market sim → awards → dispatch → sim → meter data → settlement.
- [ ] Run under both rules profiles.

**Tests:**
- [ ] `ClosedLoop`: fixed-seed scenarios under each profile and price engine produce the recorded outcomes and ledgers.
- [ ] `Oracle`: delivered energy and capacity, as measured in the sim, match what was settled.
- [ ] `Chaos`: under heavy faults, penalties increase but the system never commits capacity its forecast says it can't deliver.

### Phase 3 done when

- [ ] All five price engines implemented and tested.
- [ ] The full loop runs under both `SpokaneToday` and `RtoBaaja2108`.
- [ ] Forecasts pass backtests, including quantile calibration.
- [ ] Money is conserved exactly in every interval of every test scenario.
- [ ] Double-compensation rules pass all regulatory and property tests.
- [ ] All Phase 3 tests green in CI.

---

## Phase 4 — Dashboard

Goal: a Blazor dashboard that shows the whole system live and in replay, at full city scale.

### 4.1 API and live updates

- [ ] `Vpp.Api`: REST endpoints for queries; SignalR hub for live updates.
- [ ] Server-side throttling and downsampling, so clients get map updates at a fixed rate whatever the telemetry rate.

**Tests:**
- [ ] `Contract`: API responses match their published schemas (snapshot tests).
- [ ] Integration: SignalR clients receive updates at the configured rate under full load.
- [ ] `Load`: many simultaneous dashboard clients don't degrade ingest or dispatch.

### 4.2 Map

- [ ] WebGL map (MapLibre or deck.gl via JS interop) showing every home.
- [ ] Color modes: net load, device state, dispatch status, eligibility, circuit stress.
- [ ] Click-through from a home to its devices, history and ledger entries.

**Tests:**
- [ ] Playwright: map loads and renders 100,000 homes; frame time stays under a set budget while live updates arrive.
- [ ] Playwright: color modes and click-through work.

### 4.3 Views

- [ ] Fleet overview: available kW by service, freshness, eligibility breakdown with reason codes.
- [ ] Pools: membership, capacity, at-risk flags.
- [ ] Events: live dispatches, delivery vs target, backfill activity.
- [ ] Forecast vs actual.
- [ ] Market: bids, awards, prices by engine.
- [ ] Money: revenue, penalties, customer payments, double-compensation exclusions.
- [ ] Grid: circuit loading, overload minutes, utility vetoes.
- [ ] System health: throughput, lag, sequence gaps, solver times.

**Tests:**
- [ ] bUnit: each component renders correctly for representative and edge-case data (empty fleet, all devices stale, huge numbers).
- [ ] Unit: displayed totals equal the API's totals (no client-side rounding drift).
- [ ] Playwright + axe: no accessibility violations on any view.

### 4.4 Replay

- [ ] Scrub through a stored scenario using Phase 1 snapshots and stored telemetry.
- [ ] Side-by-side replay of the same scenario under two rules profiles or price engines.

**Tests:**
- [ ] Unit: replaying to time T shows the same state as the live run showed at T.
- [ ] Playwright: scrubbing, pausing and side-by-side mode work.

### 4.5 Scenario control panel

- [ ] Start, pause, change speed, inject events (heat spike, communications outage, utility veto) from the dashboard.

**Tests:**
- [ ] Integration: injected events reach the sim and take effect at the right sim time.
- [ ] Unit: control actions are authorized and logged.

### 4.6 Reports

- [ ] Export certification reports, annual reports and study results.

**Tests:**
- [ ] Unit: exported reports match ledger and study data exactly (snapshot tests).

### Phase 4 done when

- [ ] Every view works live and in replay at full Spokane scale.
- [ ] Map frame-time and accessibility tests pass.
- [ ] All Phase 4 tests green in CI.

---

## Phase 5 — Scale proof and studies

Goal: prove the full system scales, and produce the headline studies.

### 5.1 Full-loop scale runs

- [ ] Full loop (sim → VPP → market → settlement → dashboard) at 10,000, 100,000 and 1,000,000 homes.
- [ ] Latency curves against fleet size: ingest lag, eligibility refresh, solver time, dispatch latency, settlement time.
- [ ] NBomber load tests on the server.

**Tests:**
- [ ] `Load`: latency targets met at each scale.
- [ ] Performance regression gate on the full-loop benchmarks.

### 5.2 Soak test

- [ ] A full simulated year at speed, under each rules profile.

**Tests:**
- [ ] `Soak`: memory stable, no unbounded growth in queues or caches.
- [ ] `Financial`: money conserved across the whole year.
- [ ] `Oracle`: belief accuracy doesn't degrade over the year.

### 5.3 Study framework

- [ ] A study = scenario × rules profile × price engine × parameter sweep (adoption levels, thermostat flag, threshold values) × seeds.
- [ ] Batch runner, results store, and summary statistics with confidence bands across seeds.
- [ ] Sensitivity analysis: how much each result moves as each assumption changes.
- [ ] Every chart regenerable from a study ID plus a commit hash.

**Tests:**
- [ ] `Study`: rerunning a study from its ID and commit gives identical outputs.
- [ ] `Study`: summary statistics stay within recorded bands (golden summaries).
- [ ] Unit: confidence bands narrow as seed count increases.

### 5.4 Headline studies

- [ ] **Value of market access:** `SpokaneToday` vs `RtoBaaja2108`, across adoption levels and price engines.
- [ ] **June 2021 heat dome:** how much of the shortfall could a VPP have covered, at different adoption levels?
- [ ] **January 2024 cold snap:** can coordinated recovery avoid the backup-heat spike after setbacks?
- [ ] **Capacity accreditation:** how many kW the fleet can reliably hold for four hours, vs nameplate capacity.
- [ ] **Rule sensitivity:** effect of counting smart thermostats, and of the 5 kW per-device threshold, on eligible capacity and revenue.

### 5.5 Write-up

- [ ] Results report with method, assumptions, limitations and sensitivity analysis.
- [ ] Results presented as comparisons and ranges, not single-number predictions.
- [ ] Reproducibility appendix: study IDs, commit hashes, data versions.

### Phase 5 done when

- [ ] Full-loop scale runs meet targets at all three scales.
- [ ] The soak test passes.
- [ ] All headline studies are complete, reproducible and written up.

---

## Stretch

- An active utility agent that manages its circuits and negotiates with the VPP.
- Two competing VPPs bidding into the same market.
- Adapters for real device protocols (OpenADR 3, IEEE 2030.5), so the server could talk to real hardware.
- ML forecasting models, if they beat the baseline.

## Open questions

- Differences between the enacted Section 2108 text and the draft analysis (resolved in step 2.0).
- Customer revenue-share terms: what share of earnings goes to homeowners.
- PJM Data Miner access and terms; redistribution terms for ICE data republished by EIA.
- Which Spokane stress events map to which PJM analog windows.
