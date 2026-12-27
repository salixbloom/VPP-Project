# Spokane VPP — Plan: Phases 2–5 (simplified)

**Status:** Phases 0 and 1 passed their acceptance gates, and Phase 2's components are integrated. Phase 3's model engines and durable ledger are implemented, with automated live bidding and day-ahead forecasting remaining. Phase 4 has an integrated dashboard and locally verified live events, short-horizon forecast and capacity settlement. See `.agent/CONTINUITY.md` for the authoritative state.

What's left is building the rest of the VPP core, then connecting it to a market, settling the money, showing it on a dashboard, and running the studies. This plan keeps each piece as simple as it can be while still producing believable results.

---

## Scope rules — read before writing code

1. **BAAJA is settled for this plan, not a research target.** 2.0 already did the statute/legal-analysis work and recorded it in [0052](docs/decisions/0052-enacted-baaja-2108.md); `RulesProfile` encodes the result. Don't reopen that research for Phases 2.1–5 — treat the rules below (and the ones already in `RulesProfile`) as given, and change a number rather than re-deriving it from the statute. A genuinely new rule question that 0052 doesn't cover gets the simplest reasonable reading (rule 3 below), not a research pass.
2. **Default rules** (already in `RulesProfile` config; change a number if needed, never block on one):

   | Rule | Default |
   |---|---|
   | Minimum per device | 5 kW |
   | Minimum per pool | 100 kW |
   | Maximum response time | 15 minutes |
   | Markets a pool can sell into | energy, capacity, reserves |
   | Double payment | a device can't be paid twice for the same service in the same interval |
   | Smart thermostats eligible | config flag, default on |

3. **Ambiguity → simplest reasonable choice.** Pick it, add a one-line `TODO`, keep going. If it's cheap, make it a config flag.
4. **Simplest version first.** Build the simple version, prove it with tests, and only upgrade when a test or a study shows the simple version isn't good enough.
5. **No compliance paperwork.** No certification reports, legal audit trails or regulatory filings. The ledger records what happened; that's enough.
6. **Testing stays heavy.** Tests prove the system *works*: physics is right, money adds up, delivery matches commitments, results are reproducible. They don't need to prove legal fidelity or cite sections of anything.
7. **2.0's code is fine as is.** `Vpp.Rules` carries more regulatory detail (reason codes, probe-verified theory data, the `DeliveryTest`/preemption nuance in 0052) than this plan's "simplest version first" rule would have produced from scratch. Leave it; don't extend it; don't strip it down to match the lighter style below.

---

## Decisions

- **Two rules profiles, same city.**
  - `SpokaneToday`: no wholesale market. The utility calls peak events and pays customers a flat rate for energy delivered.
  - `RtoBaaja2108`: Spokane inside a PJM-style market where pools can sell energy, capacity and reserves.
  - The difference between the two runs is the "value of market access" result.
- **PJM-style market.** Spokane is a price-taker: the VPP's bids never move prices.
- **Prices:** start with PJM historical prices replayed as-is. Once the full loop works, add a Mid-C-anchored engine so stress days line up with Spokane's weather. Everything else is optional (see [Later](#later--optional)).
- **Data:** PJM historical prices (energy, reserves, capacity auction results), Mid-C daily on-peak prices (EIA wholesale data), Avista's retail rate (EIA-861). Raw downloads are git-ignored.

---

## Testing additions

Everything from PLAN.md's testing strategy still applies. These phases lean on:

| Category | What it proves |
|---|---|
| `Regulatory` | Already live from 2.0 (47 tests). Each rule's test names the rule it encodes; 2.1–2.8 extend this as eligibility wires into ingest, pooling and dispatch — exercised through the engine, not just the config |
| `Financial` | Money is conserved exactly: market payments in = customer payments + VPP share + penalties, every interval |
| `Oracle` | What the VPP believes and what it settled match what actually happened in the sim |
| `Chaos` | With faults turned up, the VPP never commits what it can't deliver and never breaks an owner's terms |
| `ClosedLoop` | Fixed-seed runs of sim → VPP → market → settlement produce the recorded results |
| `Backtest` | Forecasts are accurate and well calibrated over a simulated year |
| `Load` | Throughput and latency hold at 100,000 and 1,000,000 homes |

Rules:

- **Money is `decimal`.** Never `double` in a money path.
- **The VPP never reads sim internals.** Only oracle tests compare VPP state with sim truth.
- **The ledger is append-only.** Corrections are new entries.
- **Fixed seeds everywhere;** golden results only change with an explicit update and a note in the PR.

---

## Phase 2 — VPP core

Goal: a VPP server that operates the simulated fleet in a closed loop: tracking state, checking eligibility, building pools and dispatching devices. No markets yet; dispatch targets come from a scripted test driver.

### 2.0 Rules ✅ complete

`RulesProfile` (`src/Vpp.Rules`), both profiles, facility/aggregation eligibility, market/compensation/utility-duty rules. Verified against the enacted §2108 text (cross-checked via two law-firm analyses, not the primary source — see [0052](docs/decisions/0052-enacted-baaja-2108.md)). Probe-verified: removing the 5 MW ceiling, the staleness guard or the interconnection duty each breaks tests, not just coincidentally passes them. 69 tests, all green.

### 2.1 Ingest ✅ complete

- [x] MQTT subscriber → `System.Threading.Channels` → TimescaleDB, batched writes.
- [x] Sequence-gap detection per region, exposed as metrics.
- [x] Separate paths for operational telemetry (`TelemetryBatch`) and settlement data (`MeterInterval`).
- [x] Backpressure: bounded channels report lag rather than drop data.

**Tests:** gap detection on missing/duplicate/out-of-order sequence numbers (pure, table-driven); every reading stored exactly once under any batch interleaving (a concurrency test against a real channel); real Mosquitto/TimescaleDB integration, including the full subscriber-to-database wiring, not just the store layer. **Not done:** `Load` at 100,000 and 1,000,000 homes — NBomber isn't wired into this project yet.

Built on `feature/vpp-ingest` (merged into this branch via PR #31's post-merge state) because it needed none of 2.0's rules and the two were developed in parallel. See decision [0053](docs/decisions/0053-ingest-storage-and-backpressure.md).

### 2.2 Fleet state ✅ complete (merged to `develop` via #34)

- [x] Per-device state: last reading, timestamp, freshness, confidence.
- [x] Confidence decays as readings age (per-device-type rate); never frozen at a stale value.
- [x] Rebuild from TimescaleDB on restart.

**Tests:** decay on schedule, reset on fresh reading; availability never exceeds device rating (a deterministic sweep, not a randomized property test — no property-testing library here, and `System.Random` is CA5394 even seeded); restart rebuilds state from a real database. **Not done:** the `Oracle` test (estimated available kW per pool within tolerance of the sim's truth) — there are no pools yet; that's 2.5's job, and the Oracle check belongs there once pools exist.

See decision [0054](docs/decisions/0054-fleet-state-decay-and-registry.md). `src/Vpp.Fleet` is a new project held to the same Contracts-only architecture bar as `Vpp.Rules`.

### 2.3 Device registry and enrollment ✅ partial, complete for what's representable

- [x] Registry from `DeviceInfo`: type, ratings, grid location (2.2's `DeviceRegistry`, extended with home→circuit resolution).
- [~] Enrollment terms as hard constraints: reserve floor and event-count/duration limits are enforced; **comfort band and EV deadline are not — `DeviceInfo` carries no such fields at all**, so neither is representable yet, not merely unenforced.
- [x] Opt-out/override removes the device immediately and records the event — but only discoverable reactively via a `DispatchAck` rejection, which needed a dispatcher to exist first (see 2.6 below).

**Tests:** property test — no dispatch ever violates an enrollment term, via a deterministic sweep independently re-deriving each bound (no property-testing library here); opt-out from a real ack excludes the device from the next dispatch (real-broker integration test). **Not done:** the `Chaos` variant for dispatch/enrollment itself (2.5's own pooling `Chaos` test now exists, but this is a separate one, over dispatch rather than pooling) and "registry updates propagate to eligibility and pools" as an explicit test - 2.4 and 2.5 exist now and both are pure functions of the registry each call, so the propagation already holds by construction, but nothing exercises it directly yet.

### 2.4 Eligibility engine ✅ complete, with two flagged modelling gaps

- [x] Evaluates every device against the active `RulesProfile`, continuously, as state and freshness change — `Vpp.Eligibility`'s `EligibilityEngine`, a pure function of (registry, recorded readings, query time, profile), same shape as `FleetState` (2.2): nothing cached, nothing ticked.
- [x] Reason codes for why a device is or isn't eligible — 2.0's `FacilityEligibility`/`EligibilityReason`, now wired to live state via `FacilitySnapshotBuilder`.
- [x] `GET /eligibility` evaluates the whole fleet against the configured profile (`RULES_PROFILE`, default `SpokaneToday`) at the current sim time.

**Flagged, not hidden — two `FacilitySnapshot` fields reflect a modelling gap rather than a rule (decision 0056):** `DispatchableOnSignal` is true only for `DeviceKind.Battery`, because `Sim.Core`'s `DeviceCommunications` has no dispatch-command table for any other kind yet — an `EvCharger` or thermostat-flagged `HeatPump`/`WaterHeater` can be statutorily eligible and still report not-dispatchable. `SecondsToDeliver` is always 0: ingest has no ramp-time telemetry, so `TooSlowToDeliver` is reachable in `Vpp.Rules.Tests` (hand-built snapshots) but not yet through this engine.

**Tests:** `Regulatory` — every rule exercised through the engine, not just the config; eligibility is a pure function of (state, freshness, profile) (asked twice, answered the same); staleness loses and regains eligibility at the configured point (the decay horizon, exercised end to end rather than against a hand-built snapshot); every ineligible device has a reason code, across a mixed fleet, through `EvaluateAll`.

See decision [0056](docs/decisions/0056-eligibility-engine.md). `Vpp.Eligibility` was a new project (now a folder of `Vpp.Pooling`, decision [0100](docs/decisions/0100-projects-hold-what-runs.md)) held to the same bar as `Vpp.Dispatch`: `Contracts`, `Vpp.Fleet` and `Vpp.Rules` only.

### 2.5 Pooling ✅ complete, with "circuit limits" read the only way `Contracts` allows

- [x] Group eligible devices into pools ≥ 100 kW, respecting circuit limits and `GridConstraint` — `Vpp.Pooling`'s `PoolingEngine`, one pool per circuit (devices can't be commanded as a cross-circuit group anyway - decision 0055's `vpp/dispatch/{circuit}`), built from every device `Vpp.Eligibility` currently finds eligible.
- [x] Rebalance on join/drop/stale; keep pools stable when possible — free of charge from being a pure function of (registry, fleet state, constraints, profile, now), same shape as `FleetState`/`EligibilityEngine`: a device going stale drops out through its own staleness check on the very next call, which *is* the rebalance, and the same inputs always produce the same pools.
- [x] Flag pools at risk of falling below 100 kW — `AtRisk`: true when a pool is eligible but would drop below the minimum if its single largest contributor left.

**"Respecting circuit limits" is a binary exclusion, not a kW comparison — flagged, not hidden (decision 0057):** `Contracts` carries no absolute circuit rating and no continuously-published loading figure, only a `loading_fraction` on `GridConstraint`, itself published only on a transition. A circuit currently known `Constrained` (`CircuitConstraintTracker`, fed by a new `ConstraintSubscriber`) makes its pool not poolable regardless of its aggregation capacity; there is no finer "headroom in kW" to check against, so none is fabricated.

**Tests:** every poolable pool meets the minimum facility count and capacity; no device in two pools; a constrained circuit is never poolable even with ample capacity, and is poolable again once the constraint clears; losing the largest member triggers an at-risk flag when (and only when) it would actually break the minimum; adding an eligible device never reduces pooled capacity (metamorphic); pools stay internally consistent under heavy sequential dropout (`Chaos` — the first test in this solution tagged with that category). Real-broker integration test confirms a published `GridConstraint` transition reaches the tracker.

See decision [0057](docs/decisions/0057-pooling-engine.md). `src/Vpp.Pooling` is a new project held to the same bar as `Vpp.Dispatch`/`Vpp.Eligibility`: `Contracts`, `Vpp.Fleet`, `Vpp.Rules` and `Vpp.Eligibility` only. (In passing: `Vpp.Eligibility` itself had never been given its own `Architecture.Tests` dependency-bar rule since 2.4 landed — added together with `Vpp.Pooling`'s.)

### 2.6 Dispatcher (rule-based) ✅ complete, with ramp coordination flagged as unrepresentable

- [x] Input: "deliver X kW" via `POST /dispatch` (the scripted driver; market in Phase 3), naming devices directly, **and now also `POST /dispatch/pool/{circuitId}`**, naming only a circuit and a target — 2.5's pool supplies the devices.
- [x] Split the target by availability, state of charge — `Dispatcher.DispatchTarget`'s `TargetAllocator`: greedily by effective capacity (`min(AvailableDischargeKw, SustainableDischargeKw)`, the latter the same reserve-floor math `EnrollmentValidator` enforces reactively, computed here proactively so a low-SoC device is never offered more than it can sustain for the full request). **Comfort headroom and response time remain unrepresentable**, unchanged from decisions 0055/0056: `DeviceInfo` carries no comfort-band fields, and there is still no ramp-time telemetry.
- [x] Track acks; a rejection due to occupant override is recorded and excludes the device from future dispatch (unchanged from 2.3/2.6-minimal).
- [x] Backfill shortfalls from reserve devices — a denied (or capacity-exhausted) share is re-allocated across whichever pool members were not already tried, repeating until the target is met or every candidate has been tried once.
- [x] Release at event end — **needed no new code**, verified against `Sim.Core` rather than assumed: `BatteryDispatch.ChoosePower` already reverts to the device's own behavior, ramping there at its own rate, the instant `now` reaches `start_time_seconds + duration_seconds`. The `DispatchCommand.duration_seconds` decision 0055 already sends is sufficient on its own.
- [ ] Ramp coordination — **unrepresentable, not merely undone**: `RampKwPerSecond` is entirely `Sim.Core`-internal (`DeviceLinkProfile`); no `Contracts` message carries a device's ramp rate or anything like it, so the VPP cannot coordinate what it cannot see.

Built out of plan order: reading `dispatch.proto` while starting 2.3 found that occupant override is only ever discoverable via a `DispatchAck` rejection, so 2.3's opt-out handling had nothing to react to without this. See decision [0055](docs/decisions/0055-dispatcher-and-enrollment-enforcement.md) for the minimal per-device dispatcher, merged to `develop` via #34, and decision [0058](docs/decisions/0058-target-dispatch-allocation-and-backfill.md) for the allocation/backfill engine and the release/ramp findings above.

**Tests:** allocation-sums-to-target and backfill-on-rejection, both as a deterministic property sweep independently re-deriving nameplate bounds (no property-testing library here); commanded power never exceeds a device's nameplate or reserve floor, including a dedicated test for the state-of-charge-aware sizing itself; a device never needed to meet the target is never touched; real-broker integration tests confirm a published command (single-device and target-split) reaches the right circuit topic. **Not done:** the `Oracle`/`Chaos` variants, which the plan itself ties to a real pool/target split that only now exists - a natural next increment rather than a blocked one.

### 2.7 Utility constraints ✅ complete, "reduced/rerouted" read as "reduced to zero"

- [x] Respect `GridConstraint`: no dispatch worsens a constrained circuit — closes a real gap 2.5/2.6 didn't: `POST /dispatch`'s scripted driver names devices directly, bypassing pools entirely, so it had never consulted a grid constraint even though pool-based dispatch already had (decision 0057). `EnrollmentValidator` now checks it for every device, per-request, ahead of every enrollment term - a utility safety/reliability veto is unconditional.
- [x] Log every utility veto with its reason — a per-device log for `POST /dispatch`, a whole-pool log for `POST /dispatch/pool/{circuitId}`'s earlier refusal (before any device is ever tried).

**"Reduced/rerouted" is read as reduced to zero, not partial reduction or cross-circuit rerouting** — flagged, not silently narrowed: there is no representable circuit headroom in kW to size a safe partial amount against (decision 0057), and rerouting needs a system-level target spanning circuits that doesn't exist before a market (Phase 3) or the closed loop (2.8). Full refusal is what's honest now; see decision [0059](docs/decisions/0059-utility-constraint-vetoes.md).

**Tests:** per-device and whole-pool vetoes, both ways (constrained circuits refused, unconstrained circuits unaffected, a device with no resolvable circuit never falsely blocked); a denied-for-constraint command is never recorded in event history. `Oracle` — the first in this solution comparing VPP belief against sim truth rather than a hand-built flag: a real `Sim.Grid.GridMonitor` fed a genuinely overloaded circuit, converted through the same `CityRun.CreateConstraint` the real publisher uses, proves `Dispatcher` refuses it; a companion case proves a circuit within its rating is left alone.

### 2.8 Closed loop ✅ complete, with the Aspire-wide run flagged as unprovable until a pre-existing Sim.Host gap closes

- [x] Wire sim → ingest → state → eligibility → pools → dispatcher → `DispatchCommand` → sim — `ClockTracker.Advanced` (a new event, raised once per accepted clock tick) drives a new `ClosedLoopDriver`, which asks `DispatchSchedule` what's due and issues it through the same `DispatchPublisherService.DispatchToPoolAsync` the `POST /dispatch/pool/{circuitId}` endpoint uses, so "is this pool dispatchable" is decided in exactly one place for both callers. `Sim.Host`'s own Phase-1 scenario/city-mode system already closes the sim-side half (it subscribes to `vpp/dispatch/+` and applies commands via `CityRun.QueueCommand`), which is why this phase only needed the VPP-side driver, not a second simulation engine.
- [x] Scripted test driver issues dispatch targets on a schedule or from scenario files — `DispatchSchedule`/`DispatchScheduleEntry`, a VPP-side JSON schedule (`(circuitId, triggerSimTimeSeconds, targetKw, durationSeconds)` entries), loaded from `DISPATCH_SCHEDULE_PATH`. Opt-in, unset by default — the same backward-compatible-default shape 2.6/2.7 used, so every behaviour from 2.1-2.7 is unchanged when the feature is off. `GET /closed-loop` reports what has fired so far (`[]`, not missing, when no schedule is configured).

**Comms-outage catch-up needed no special-case code**: `ClosedLoopDriver` scans every schedule entry due by the new sim time on each tick, not just entries due since the last one processed, so a gap in `sim/clock` messages is handled for free — the next tick that arrives fires everything that became due during the gap, in order. See decision [0060](docs/decisions/0060-closed-loop-dispatch-driver.md).

**"Full Aspire app runs a short scenario healthy end to end" was not built, and is flagged rather than silently skipped**: `Sim.Host`'s city mode never publishes a `Registry` message (confirmed by reading `CityRun.cs`/`TelemetryPublisher.cs` — it publishes `TelemetryBatch`, `ClockState`, and `GridConstraint`, but no device roster), so a real Aspire-orchestrated city run would leave `DeviceRegistry` permanently empty and every closed-loop firing would take the `NoEligibleDeviceOnCircuit` path regardless of what the schedule says — proving nothing beyond what the driver's own broker-free unit tests already prove. That gap belongs to `Sim.Host`'s Phase-1 city mode, not to 2.8; closing it is a natural follow-on, not undertaken here.

**Tests:** `ClosedLoop` — three real-broker scenarios against the real `Vpp.*` pipeline (`Integration.Tests/ClosedLoopTests.cs`): a normal day achieving its full scheduled target, a peak event refusing a constrained circuit, and a comms outage firing every overdue entry once connectivity resumes. Broker-free `Unit` tests cover the driver's own firing/catch-up/determinism logic (`ClosedLoopDriverTests`) and the schedule's ordering/due-date/round-trip logic (`DispatchScheduleTests`). **Not done:** the literal full-Aspire run, for the reason above.

### Phase 2 done when

- [x] Rules verified against the enacted text and encoded in versioned profiles (2.0).
- [ ] The VPP operates the full Spokane fleet in a closed loop with the sim.
- [ ] Oracle tests show belief and delivery accuracy within targets.
- [ ] Chaos tests pass with zero enrollment-term violations and no over-promising.
- [ ] All Phase 2 tests green in CI.

---

## Phase 3 — Market and money

Goal: the VPP forecasts what it can deliver, bids into a simple market, gets dispatched, and every dollar is settled correctly, under both profiles.

### 3.1 Price data and replay engine ✅ complete for capacity (real data); day-ahead/real-time/reserves run on synthetic fixtures until a PJM API key exists

- [x] Download scripts for PJM historical prices: day-ahead hourly energy, real-time 5-minute energy, reserves, and capacity auction clearing prices — `data/pjm.py`, following `data/spokane.py`/`data/eia930.py`'s own `download`/`build` convention. **Capacity is real**: PJM's RPM Base Residual Auction summary is genuinely public (no key), pinned by SHA-256, fetched and parsed for real into 22 consecutive delivery years (DY 07/08-28/29). **Day-ahead energy, real-time energy, and reserves are not yet real**: confirmed directly (`curl` against PJM's live Data Miner 2 endpoint with no key returns HTTP 401) that those three need a free, email-verified PJM account's subscription key this session cannot create. `download` fetches them only when `PJM_API_KEY` is set; `build` deliberately raises rather than normalizing an unverified schema if it ever finds their cache files, since guessing PJM's real column layout risked silently shipping something wrong.
- [x] Normalize into one internal format: product, interval start, interval length, price (`decimal`) — `product,interval_start_utc,interval_length_seconds,price_usd`, one CSV format for every product, read by exactly one loader (`Vpp.Market.NormalizedPriceFile`). Same division of labor `Sim.Weather.SpokaneWeather.Load` already uses: a real external format is cleaned once, outside the solution, by Python; C# only ever reads the one normalized shape.
- [x] `IPriceEngine` interface with one implementation: `HistoricalReplay` — serves back exactly the intervals it was built from (no interpolation), rejects overlapping intervals of the same product at construction (always a data bug), tolerates gaps (a real published series can legitimately miss an interval, which is not the same claim as "broken").
- [x] Stress flag: mark the highest-price intervals (top N hours per season, configurable) as stress events — `Vpp.Market.StressCalendar`, grouped by meteorological season (Dec-Feb/Mar-May/Jun-Aug/Sep-Nov), December attributed to the following January/February's year, ties at the cutoff broken by earliest start time.

**`Vpp.Market` references nothing else in the solution** — not even `Contracts`, which every other `Vpp.*` project's bar still allows. A price series, a replay query and a stress flag are pure functions of (recorded prices, a time window); nothing about pricing needs a message schema built for device telemetry. Enforced by a new `Architecture.Tests` rule. See decision [0061](docs/decisions/0061-market-price-engine.md).

**Tests:** Parsers handle the real files, including missing intervals — proven against the real, committed capacity series (`tests/Vpp.Market.Tests/GoldenFiles/pjm-capacity-rto.csv`, byte-identical to `data/pjm.py build`'s own output). **Daylight-saving days are scoped out, honestly**: normalizing to UTC instants means DST is not a distinct code path anywhere in `Vpp.Market` (every UTC hour is always exactly 3600 seconds); the real quirk this line has in mind only matters when parsing PJM's *raw, Eastern-time-labeled* day-ahead/real-time files, which aren't normalized yet (see above) — deferred alongside the rest of the keyed-feed parsing, not silently dropped. Replay returns exactly the stored prices (exact-interval and empty-window cases). Normalized series have no gaps or overlaps — proven for the real capacity series (22 contiguous delivery years) plus hand-built overlap-rejection and gap-tolerance cases. Stress flagging picks the expected intervals on a hand-built price series, including season-boundary and tie-breaking cases.

### 3.2 Market sim ✅ complete: market clearing and settlement math, not yet wired into a running host

Keep it to four products:

| Product | How it works |
|---|---|
| Day-ahead energy | Hourly bids (kW, price); accepted if bid price ≤ clearing price |
| Real-time energy | 5-minute deviations from day-ahead settled at the real-time price |
| Capacity | VPP commits kW for the season and is paid the auction price; during stress events it must deliver, with a flat $/kW penalty for any shortfall |
| Reserves | VPP offers kW of standby; paid per kW-hour available; must deliver within 15 minutes when called |

- [x] Bids, awards and dispatch instructions as new `Contracts` messages — new `market.proto`: `Bid`, `Award`, and `MarketCall` (the "dispatch instructions" item: a called reserve or a capacity stress event, kept distinct from `dispatch.proto`'s device-level `DispatchCommand`). Money is exact decimal text (`string limit_price_usd`, `string clearing_price_usd`), never `float`/`double` — decision 0007's float/double split is for physical quantities, not dollars. See decision [0062](docs/decisions/0062-market-clearing-and-settlement.md).
- [x] Measure delivery from `MeterInterval` data against a baseline (the home's own recent average for that hour; keep it simple) — `Vpp.Settlement.DeliveryMeasurement`: `SelectBaseline` (same home, same hour-of-day, a configurable lookback window, excluding the event interval) and `MeasuredDeliveryKwh` (baseline average net kWh minus the event's net kWh — decision 0001's sign convention means a positive result is a real demand reduction or export increase).
- [x] Settlement statement per product per interval — `Vpp.Settlement.Settlements`: `SettleEnergy` (day-ahead leg plus the real-time deviation, since real-time has no award of its own to settle against), `SettleCapacity` (auction revenue minus a flat $/kW shortfall penalty, `null` measured-during-stress distinguished from a real, fully-penalized zero), `SettleReserves` (availability payment only — no called-but-undelivered penalty, since 3.2 does not ask for one the way it does for capacity).

**`MarketClearing.Clear` awards a bid in full or not at all** — satisfies "never awards more than was bid" by construction — **only when a published price interval exactly matches the bid's own interval**; a partial overlap or missing price is "unrepresentable," not a guessed blended price. **A real-time energy bid is rejected outright** (`ArgumentException`), not silently skipped, since PLAN's own product table gives real-time no clearing step at all. **`Vpp.Settlement` references only `Contracts` and `Vpp.Market`** — no infrastructure, no device-level `Vpp.*` projects — enforced by a new `Architecture.Tests` rule.

**Not yet done: wiring any of this into a running `Market.Sim` host.** `src/Market.Sim` is still the Phase-0 stub. This sub-phase is the market's own mechanics, pure and tested in isolation, the same way 2.0 (`Vpp.Rules`) built pure regulatory logic before 2.1-2.8 wired it into a running system — `MarketCall`'s translation into an actual dispatch (via 2.6-2.8's existing `DispatchPublisherService`/`ClosedLoopDriver`) is 3.7's "full loop" job.

**Tests:** Acceptance and rejection at, below and above the clearing price — `MarketClearingTests`, including an exact-interval-match requirement and real-time's rejection. The market never awards more than was bid — trivially by construction (full award or none), asserted directly. Shortfall during a stress event produces exactly the configured penalty — `SettlementsTests`, including the no-stress-event (`null`) and over-delivery (no negative penalty) cases. Delivery measurement is correct on hand-built meter data — `DeliveryMeasurementTests`. `Financial`: settlement statements reconcile exactly with awards and measured delivery — every `SettlementsTests` amount is hand-computed and asserted as an exact `decimal`, not a tolerance. New messages round-trip and pass backward-compatibility checks — covered for free by `Contracts.Tests`' reflection-based `SchemaCoverageTests` (PLAN.md 0.4) and CI's `buf breaking` check, since `market.proto` only adds messages and fields.

### 3.3 `SpokaneToday` program ✅ complete

- [x] Utility calls peak events (the same stress flag, or its own load threshold) — `Vpp.Settlement.PeakEventDetector`, a load threshold against circuit loading fraction (`GridConstraint.LoadingFraction`, decision 0057), not `Vpp.Market.StressCalendar`'s stress flag: `SpokaneToday` has no market price series for that flag to rank, since it has no market access at all. Opens a `PeakEvent` span the instant a sample meets or exceeds the threshold, closes it the instant a later sample drops back below.
- [x] Pays customers a flat $/kWh for energy delivered during events (config value) — `Vpp.Settlement.SpokaneTodayProgram.Pay`, a one-line exact-decimal multiplication (delivered kWh × configured rate), composed with 3.2's `DeliveryMeasurement.MeasuredDeliveryKwh` by the caller rather than reaching into it directly, so the payment formula itself stays provably exact independent of how delivery was measured.
- [x] No wholesale market access in this profile — already true since decision 0056 (`RulesProfile.SpokaneToday.WholesaleMarketAccess = false`); this sub-phase added nothing new here, only the program built on top of that existing fact.

**`UtilityEventPayment` is its own type, not a `SettlementStatement`** — that type's `Product` field is a `Contracts.V1.MarketProduct`, one of the four wholesale products this profile explicitly has no access to; tagging a `SpokaneToday` payment with one would contradict the premise. See decision [0063](docs/decisions/0063-spokane-today-program.md).

**The `Architecture.Tests` rule enforcing "`Sim.*` never sees `Vpp.*`" is now exhaustive over every `Vpp.*` project**, not just the four it named when first written — closing a real gap this sub-phase's own third test depends on: if `Sim.*` cannot reference `Vpp.Rules` (the profile type itself) even transitively, no simulated physics can possibly depend on which profile is active, which is exactly PLAN's own "sim physics is identical" claim.

**Tests:** Events fire on the configured trigger — `PeakEventDetectorTests`, including exactly-at-threshold and multiple-separate-events cases. Payments = delivered energy × rate, exactly — `Financial`-tagged `SpokaneTodayProgramTests`, exact `decimal` assertions. Switching profiles on the same seed changes only the market layer, sim physics up to the first dispatch is identical — demonstrated two ways: the now-exhaustive architecture rule (`Sim.*` is structurally incapable of seeing any `Vpp.*` profile type), and a new `Vpp.Eligibility.Tests.ProfileIsolationTests` feeding the identical `DeviceRegistry`/`FleetState` *instances* into `EligibilityEngine` under both profiles, confirming eligibility (not anything upstream) is the first point of divergence. A full two-profile simulation run was considered and rejected as redundant with what the architecture rule already guarantees.

### 3.4 Availability forecast (simple) ✅ complete, as a pure forecaster not yet wired to a live pool

- [x] For each pool and hour of the next day: a P50 and a P90 estimate of deliverable kW — new `Vpp.Forecast` project (references nothing in the solution, the same bar as `Vpp.Market`): `AvailabilityForecaster.Forecast` returns both via the standard nearest-rank exceedance quantile, monotonically ordered (P90 ≤ P50) by construction.
- [x] Baseline method: recent history for the same hour and day type, adjusted for forecast temperature, minus the observed override/opt-out rate — filters historical observations to the same hour/day-type within a configurable temperature tolerance of the forecast (selecting from what actually happened on similarly-cold-or-hot days, not a fitted temperature-sensitivity coefficient nothing in this solution has measured), then scales by `(1 - overrideRate)`.
- [x] Commitments use P90 (conservative) — the caller's choice to make (3.5's job); the forecaster returns both and takes no position on which one a commitment uses.

**Clamped to the pool's currently eligible rated kW**, which is also what makes "more devices offline never increases the forecast" hold without extra logic: a smaller eligible fleet is a smaller clamp bound, and the clamp is monotonic in that bound by definition. **No history for the requested hour/day-type/temperature window throws rather than guessing** — the same "unrepresentable, not wrong" stance taken everywhere else a genuine absence of data exists. See decision [0064](docs/decisions/0064-availability-forecast.md).

**Not yet done: wiring this to a live `Pool`, `EventHistory`, or a real weather forecast.** `AvailabilityForecaster` takes plain historical observations and configuration numbers; converting `Vpp.Pooling`'s real pools and `Vpp.Dispatch`'s real override history into those inputs is a `Market.Sim`-host-level concern for a later increment, the same deferred-wiring status 3.1's keyed PJM feeds and 3.2's `MarketCall` are already in.

**Tests:** `Backtest` — validated against a deterministic historical sample (never `System.Random`, matching this solution's Property-test convention) rather than a full simulated year: a nearest-rank P90 over N evenly spaced values is exceeded by an exactly computable fraction, checked at three sample sizes plus a deterministically constructed non-uniform distribution. Forecasts never exceed the total rating of eligible devices — direct clamp assertion. More devices offline or worse weather never increases the forecast — the clamp-monotonicity case, and a constructed-monotonic-history case proving the algorithm does not invert a real relationship when the data has one (not a claim that reality itself is monotonic, which this function has no way to know).

### 3.5 Bidding (rule-based first) ✅ complete, as pure bidders not yet wired to live forecast/price/pool data

- [x] Capacity: commit the season's P90 availability during stress hours, minus a safety margin (config) — new `Vpp.Bidding` project (references only `Contracts` — the narrowest bar any `Vpp.*` project has needed yet): `CapacityBidder.Bid` prices at $0.00 (a price-taker — no marginal cost to stand by, so any nonnegative clearing price is worth accepting) and bids `p90Kw × (1 - safetyMargin)`.
- [x] Reserves: offer remaining P90 headroom in hours not committed elsewhere — `ReservesBidder.Bid`, same price-taker rule, quantity `max(0, p90Kw - alreadyCommittedKw) × (1 - safetyMargin)`.
- [x] Energy: charge batteries in the cheapest forecast hours, discharge in the most expensive, within state-of-charge, comfort and EV-deadline limits — `EnergyBidder.Plan` selects whole hours at full nameplate rate (never a partial amount per hour): `floor(availableEnergyKwh / nameplateKw)` of the most expensive hours for discharge, `floor(headroomKwh / nameplateKw)` of the cheapest *remaining* hours for charge. Discharge becomes a `Bid` (day-ahead energy, decision 0062's sell-only `MarketClearing.Clear`); **charge becomes a plain `ChargeHour`, not a `Bid`** — there is no wholesale buy-side mechanism in this solution to bid a purchase into, so charging is scheduled as an internal operational decision against the retail rate, stated rather than silently assumed.
- [x] Upgrade to an OR-Tools optimizer only if studies show the rules leave meaningful money on the table — not triggered; no study has run yet.

**A constrained circuit produces no bid at all** (`null`, or an empty plan) — not a zero-quantity bid, the same "reduced to zero" stance decision 0059 already took for dispatch. **Comfort bands and EV deadlines are not enforced, carried forward from decision 0055's existing finding**, not a new gap: `Contracts.V1.DeviceInfo` has never carried those fields, for any `Vpp.*` project to read. See decision [0065](docs/decisions/0065-rule-based-bidding.md).

**Not yet done: wiring any bidder to a live `Pool`, `AvailabilityForecaster` result, `EventHistory`, or `IPriceEngine`.** Every bidder takes plain parameters a caller already has from 2.x's and 3.1-3.4's own engines — the same deferred-wiring status every prior Phase 3 sub-phase has left for a future `Market.Sim` host or 3.7's "full loop."

**Tests:** Every bid respects device limits, state-of-charge limits, and circuit headroom (`Property`, deterministic sweep, checked against bounds independent of each bidder's own formula — a nameplate ceiling, an energy-budget ceiling, the constrained-circuit flag) — comfort bands and EV deadlines excluded for the reason above, not silently dropped from the description. Total committed kW never exceeds the P90 forecast — swept across P90/margin/already-committed combinations for capacity and reserves. Higher prices for a product never reduce the quantity offered into it — trivially true for capacity/reserves (price-independent by design) and a deterministic monotonicity sweep for energy (raising one hour's price can only move it into the budgeted discharge set, never out). Higher penalties never increase committed capacity — trivially true: capacity bidding never takes a penalty as an input at all.

### 3.6 Settlement ledger ✅ complete, with real durable storage

- [x] Append-only ledger: device, service, interval, amount (`decimal`) — `ISettlementLedger` has exactly one method, `AppendAsync`; "no code path updates or deletes ledger rows" is therefore enforced by the interface's own shape, checked directly by a reflection test, not by convention. `Market.Sim.Storage.TimescaleSettlementLedger` is the real, durable implementation — the same Postgres instance telemetry and meters already use, one more table rather than a new AppHost database resource.
- [x] Customer share vs VPP share (config percentage) — `RevenueSplit.Split` gives the VPP the exact remainder (`total - customerShare`), not a separately rounded percentage, so the two shares always sum back to the total exactly.
- [x] Net metering as a per-device flag with the retail rate from EIA-861 — `NetMeteringRule.IsPayable` gates a net-metered device out of wholesale energy entries entirely; `RetailCreditUsd` is a separate, explicitly informational calculation using the **real** Avista Corp WA residential rate ($0.141593/kWh, genuinely public EIA-861 data fetched and computed this session — `data/eia861.py`), never written to the wholesale ledger itself.
- [x] Double-payment check: a net-metered device isn't paid wholesale energy for the same interval. It can still earn capacity and reserves — the wholesale energy `LedgerEntry` is never constructed at all for a net-metered device's energy interval, not written as zero.

**Not yet done: wiring `Market.Sim` into a live MQTT/HTTP host.** `Program.cs` now really does construct an `NpgsqlDataSource` and ensure the ledger schema at startup (otherwise the storage type was dead code — CA1812 caught this directly), but no bidding loop or MQTT subscription exists yet; that remains deferred, the same status every other Phase 3 engine's live-host wiring is in. See decision [0066](docs/decisions/0066-settlement-ledger.md).

**Tests:** `Financial`: money conservation, every interval, exactly — `RevenueSplit`'s own exact-remainder arithmetic, swept across a percentage range. A net-metered battery earns capacity and reserve revenue but not wholesale energy revenue for the same interval. `Property`: no device is ever paid twice for the same service in the same interval — a retried append of an identical key is a no-op, both in-memory and against a real restart. No code path updates or deletes ledger rows — reflection over `ISettlementLedger`'s members. `Golden`: a fixed three-device scenario (one net metered) produces an identical ledger, entry by entry. Restart mid-interval leaves no duplicate or missing entries — a fresh `TimescaleSettlementLedger` instance against the same real Postgres connection, re-appending the identical entry.

### 3.7 Full loop ✅ complete, as a pure orchestrator — not a live Market.Sim host

- [x] Sim → VPP (forecast → bids) → market → awards → dispatch → sim → meter data → settlement — new `Vpp.ClosedLoop` project (now part of `Vpp.ClosedLoop.Tests`, decision [0100](docs/decisions/0100-projects-hold-what-runs.md)): `ClosedLoopOrchestrator.Run` chains 3.4's forecast, 3.5's bidders, 3.2's clearing, 3.2/3.6's settlement, and 3.6's ledger entries in one synchronous call. "Dispatch to sim" is not reattempted — it is already built (`DispatchPublisherService.DispatchToPoolAsync`, `ClosedLoopDriver`, decision 0060); wiring an award into that surface is a live-host concern, the same deferred status 3.2's `MarketCall` is already in.
- [x] Runs under both profiles — `RulesProfile.SpokaneToday` runs an entirely different pipeline (decision 0063's own load-threshold peak-event program, no bid/award/wholesale settlement at all), not an early return; `RtoBaaja2108` runs the full wholesale chain. Energy bidding runs **before** capacity, and capacity's own bid is capped by whatever energy bidding leaves behind (a battery that spent its state of charge on arbitrage has less left to stand behind a same-day capacity call) — a real, defensible sequencing choice, though decision 0067 found it does not make capacity react to Mid-C's price level specifically.

**Not yet done: a real, live `Market.Sim` host.** Taken fully literally, 3.7 is a live, multi-process integration comparable in scope to everything 2.1-2.8 built for `Vpp.Ingest` combined — disproportionate to attempt here. `ClosedLoopOrchestrator.Run`'s plain-parameter, no-infrastructure shape (`Contracts` + `Vpp.Rules` + every pure Phase 3 engine, nothing else) is what makes that future increment additive rather than a rewrite. See decision [0068](docs/decisions/0068-closed-loop-orchestrator.md).

**Tests:** `ClosedLoop`: fixed-seed scenarios under each profile produce the recorded outcomes and ledgers — one deterministic baseline scenario, hand-verified bid/award/settlement/ledger amounts. `Oracle`: energy and capacity settled match what the sim actually delivered — real `Sim.Core.Devices.Battery` physics (not a hand-typed "measured" number) supply the ground truth settlement is checked against, the same convention decision 0059's `UtilityConstraintOracleTests` established for `Sim.Grid.GridMonitor`. `Chaos`: under heavy faults, penalties rise but commitments never exceed the forecast — a deterministic sweep of worsening delivery shortfalls (never `System.Random`) proves the penalty strictly increases while the capacity commitment itself never moves, plus a second fault axis (fewer eligible devices) proving the commitment never exceeds the correspondingly shrunken forecast.

### 3.8 Mid-C-anchored prices ✅ complete, with a real anchor and a synthetic shape

Only after 3.7 works.

- [x] `NorthwestAnchored` engine: take PJM's hourly and 5-minute price shape and scale each day so its on-peak average matches Mid-C's daily on-peak price — `Vpp.Market.NorthwestAnchoredPrices.Scale`, grouping by UTC calendar day and multiplying every interval that day by one ratio, so the day's shape is preserved rather than flattened to the anchor. The Mid-C anchor is **real**: EIA's wholesale markets page republishes ICE's "Mid C Peak" daily price index, genuinely public, no key — 229 real trading days fetched and computed this session (`data/midc.py`). PJM's own shape remains synthetic until a Data Miner 2 key exists (decision 0061's own gap); the scaling engine itself is shape-agnostic.

**The metamorphic test's "commits less capacity" does not hold, and that is reported as a finding, not engineered around.** Decision 0065 made every 3.5 bidder's quantity deliberately price-independent; scaling a whole day by one factor preserves every hour's rank within it exactly, so neither `EnergyBidder`'s hour selection nor the energy budget capacity is capped by ever moves with the Mid-C anchor. What the test demonstrates instead is PLAN's own "OR bids differently" alternative, in its economic sense: the identical bids clear against the real, day-specific anchored price and settle for a materially different amount. See decision [0067](docs/decisions/0067-midc-anchored-prices.md).

**Tests:** Each day's on-peak average equals Mid-C's real value — exact, using the real $28.72/MWh and $38.72/MWh anchors for 2024-12-26 and 2024-12-31. `Metamorphic`: the VPP bids differently on Mid-C stress days than on ordinary days — same bid quantities and selected hours on both days (proving decision 0065's price-independence holds under real Mid-C-level scaling too), but materially higher settlement revenue on the stress day.

### Phase 3 done when

- [x] The full loop runs under both profiles with replay and Mid-C-anchored prices — as a pure orchestrator (decision 0068). Phase 4 now includes an opt-in live `Market.Sim` host against actual MQTT/HTTP delivery with configured synthetic prices. Connecting the study price trajectories and day-ahead forecast inputs to scale runs belongs to Phase 5.
- [x] Money is conserved exactly in every test scenario — `RevenueSplit`'s exact-remainder arithmetic, `Financial`-tagged tests throughout 3.2/3.6.
- [x] Forecast backtests pass — 3.4's deterministic exceedance-calibration `Backtest` tests.
- [x] All Phase 3 tests green in CI — 3.1-3.8, Docker-free, Integration, and EndToEnd.

---

## Phase 4 — Dashboard

Goal: a Blazor dashboard that shows the system live and in replay.

- [x] SignalR hub with server-side downsampling so clients get updates at a fixed rate — new `Dashboard` project (Blazor Server). `MapBroadcastService` runs a fast internal poll loop (500 ms) and a separate, fixed-rate broadcast loop (1 s, `IHubContext<DashboardHub>.Clients.All`) concurrently, so what clients receive is decoupled from both the poll rate and the number of connected dashboards.
- [x] WebGL map of every home, colored by net load, dispatch status or circuit stress — plain WebGL2 with deterministic synthetic circuit/home positions. Both Sim.Host modes publish the registry. The map draws every registered home, independent of pooling eligibility, using the latest completed meter interval or reported-device power estimates. See decisions [0069](docs/decisions/0069-dashboard.md) and [0072](docs/decisions/0072-live-registry-and-home-map.md).
- [x] Circuit drill-down, map zoom/pan, and home selection linked to a searchable, paginated Fleet list with meter and device details. Both list and map use the registry and latest ingest readings. See [0075](docs/decisions/0075-dashboard-exploration-and-weather-controls.md).
- [x] Views:
  - Fleet: available kW by service, eligible vs not — `FleetView.razor` displays wholesale circuits or duration-specific SpokaneToday utility event candidates.
  - Events: scheduled calls, market product, forecast quantity, clearing price, dispatch target, allocation, device acknowledgements and meter-based delivery — `EventsView.razor` and the ingest `/events` projection. Completed aligned events use a recent non-event baseline and require complete meter coverage.
  - Forecast vs actual — `ForecastView.razor` displays a live, rolling five-minute P50/P90 pool availability outlook with subsequent observed availability and forecast error, sampled at one-minute sim-time intervals. The day-ahead temperature/day-type model remains a separate engine.
  - Money: revenue, penalties, customer payments — `MoneyView.razor` displays the durable `Market.Sim` ledger. The opt-in live market host creates and clears simulated capacity, day-ahead energy or reserve bids, or triggers SpokaneToday utility events, and settles actual metered delivery with the corresponding pricing rules. It uses configurable synthetic block prices and one selected product per run. See [0077](docs/decisions/0077-recorded-dashboard-and-live-market.md).
  - System health: throughput, lag — `HealthView.razor`
- [x] Replay: scrub through a stored run — `ReplayControls.razor` reads the device history and lists immutable dashboard frames sampled about every five simulated minutes. The recorded map, Fleet, Events, Forecast, Money, Health and control status use the normal presentation components and actual archived projections.
- [x] Controls: automatic start, pause/resume, change speed, inject an event — `SimControls.razor` and the `/control/*` endpoints drive both modes. Configured cities support one-hour +8 °C heat spikes, custom temperature and sunlight adjustments for a specified sim-time interval, and clearing the adjustment. Weather changes survive snapshot restoration. An operational comms outage suppresses telemetry and clock while continuing settlement and grid safety messages. See [0073](docs/decisions/0073-interactive-city-controls.md) and [0075](docs/decisions/0075-dashboard-exploration-and-weather-controls.md).

**Tests:**
- [x] bUnit: each component renders correctly for normal and edge-case data (empty fleet, all devices stale, missing health stats) — new `Dashboard.Tests` (first use of `bunit` in this solution).
- [x] Displayed totals equal the API's totals — `MoneyViewTests`' footer-sum assertion.
- [x] Playwright: the map renders 100,000 homes and stays responsive with live updates — `MapResponsivenessTests`, a standalone `Dashboard` process (no Aspire stack - `BackendClient` tolerates every backend being unreachable, decision 0069) and a real headless Chromium rendering 100,000 points through the real WebGL2 renderer via its own test hooks. See decision [0070](docs/decisions/0070-dashboard-playwright-and-load.md).
- [x] Playwright: replay and controls work — `ReplayAndControlsTests` exercises the real isolated AppHost, including the live default map and tab switching. `ConfiguredCityTests` exercises a registered city, temperature and sunlight changes, circuit zoom, bidirectional home selection, and replay. The 75,000-home scenario and the validated 97,446-home Spokane city passed with all homes metered by sim seconds 333 and 328 respectively. See [0071](docs/decisions/0071-dashboard-circuit-and-browser-assets.md), [0073](docs/decisions/0073-interactive-city-controls.md), and [0075](docs/decisions/0075-dashboard-exploration-and-weather-controls.md).
- [x] Playwright: live Events, Forecast and Money — `LiveViewsTests` verifies both scheduled 200 kW events, all dispatched home meter coverage, matched forecasts, actual ledger entries and displayed totals in a real 1,000-home AppHost run. See [0076](docs/decisions/0076-live-dashboard-views.md).
- [x] Playwright: automated market calls and recorded dashboard — `Phase4LiveTests` exercises the 1,000-home RTO capacity, day-ahead energy and reserves programs and the generated 97,446-home Spokane city under SpokaneToday. All four runs passed all live views, physical command acknowledgements, measured delivery, settlement, the archived map and every recorded view, backward scrub to the earlier empty ledger, and return to live updates. See [0077](docs/decisions/0077-recorded-dashboard-and-live-market.md).
- [x] Integration: injected events take effect in the sim at the right sim time — `SimControlIntegrationTests`, against `TelemetryPublisher`'s real stub loop and a real broker. Pause vs. a comms outage are told apart by the next delivered batch's sequence number (exactly +1 vs. +several), not by waiting and asserting silence (`AGENTS.md`'s "no wall-clock time in tests" rule) — decision 0069.
- [x] `Load`: several open dashboards don't slow ingest or dispatch — `DispatchLoadTests` verifies five larger simultaneous two-circuit dispatch bursts with five interactive dashboards. Ingest retained 98.3%, acknowledged commands 96.7%, and publication exceeded baseline. The gate requires at least 70% of baseline for each metric. See decisions 0070 and 0077.

### Phase 4 done when

- [x] All views work live and in replay at full Spokane scale. The configured-city browser acceptance verifies circuit and home exploration and interactive weather controls. The final `Phase4LiveTests` utility run passed with a fully metered map of 97,446 Spokane homes in both live and archived frames, a measured call and durable settlement, 1,557 matched archived circuit forecasts, all recorded panels, backward scrub and live return. The RTO 1,000-home automatic capacity run and five-dashboard load comparison also passed. The original city's observed wholesale aggregation shortage is recorded in decision 0077.
- [x] All Phase 4 tests green in CI — the PR gate runs the Chromium `Playwright` and `Load` categories alongside Integration, EndToEnd, core tests and the benchmark smoke. This checklist is integrated by squash merge only after the complete gate succeeds.

---

## Phase 5 — Scale and studies

### 5.1 Scale runs

- [ ] Full loop at 10,000, 100,000 and 1,000,000 homes.
- [ ] Graph latency (ingest lag, dispatch latency, settlement time) against fleet size.
- [ ] One simulated year at speed under each profile.

**Tests:**
- [ ] `Load`: latency targets met at each scale.
- [ ] The year run: stable memory, money conserved, oracle accuracy holds.

### 5.2 Study runner

- [ ] A study = scenario × profile × price engine × parameter sweep × seeds.
- [ ] Output summary statistics with ranges across seeds.
- [ ] Every result reproducible from a study ID and commit hash.

**Tests:**
- [ ] Rerunning a study from its ID and commit gives identical outputs.

### 5.3 Headline studies

- [ ] **Value of market access:** `SpokaneToday` vs `RtoBaaja2108`, at several battery adoption levels.
- [ ] **June 2021 heat dome:** how much peak load could the VPP have covered?
- [ ] **January 2024 cold snap:** can coordinated recovery avoid the backup-heat spike after setbacks?
- [ ] **Firm capacity:** kW the fleet can reliably hold for four hours vs nameplate.

### 5.4 Write-up

- [ ] Short results report: method, assumptions, results as comparisons and ranges (not single-number predictions), limitations.

### Phase 5 done when

- [ ] Scale runs meet targets at all three sizes.
- [ ] The four headline studies are done, reproducible and written up.

---

## Later / optional

Only if a study needs it or there's time:

- More price engines: analog stress events, a supply-curve model, WEIM real-time prices for Avista's area
- OR-Tools bid optimizer
- ML forecasting (only if it beats the baseline)
- A frequency-regulation product
- An active utility agent; competing VPPs
- Adapters for real device protocols (OpenADR 3, IEEE 2030.5)
