# Spokane VPP — Plan: Phase 0 & Phase 1

A C# / .NET simulation of a Spokane-scale city (~100,000 homes, scaling to 1,000,000) with behind-the-meter devices (batteries, EVs, solar, heat pumps, water heaters), plus a virtual power plant (VPP) server that pools those devices and sells grid services under BAAJA Section 2108-style rules.

This document covers:

- **Phase 0 — Foundations:** repo, orchestration, contracts, conventions, test infrastructure.
- **Phase 1 — Simulation:** the city, device physics, occupants, grid, comms, telemetry, and the fast event-driven engine.

Later phases (VPP server, market + settlement, dashboard, scale proof) are out of scope here, but Phase 0 and 1 are designed so those phases plug in without rework.

---

## Guiding principles

1. **Testing is the product.** Every model, rule and pipeline stage ships with tests proving it is correct. Untested code isn't done. See [Testing strategy](#testing-strategy).
2. **Contracts first.** Message formats and conventions are fixed before model code. Everyone else depends on them.
3. **Determinism everywhere.** Same scenario + same seed = bit-identical results, regardless of thread count or engine.
4. **Reference before fast.** A simple brute-force engine is built and trusted first. The optimized event-driven engine must match it.
5. **Measure, don't guess.** Performance claims come from benchmarks and live metrics, tracked over time.
6. **Write decisions down.** Conventions and trade-offs live in `docs/decisions/`, not in chat history.

---

## Testing strategy

This applies to the **entire project**, not just Phases 0 and 1.

### Tooling

| Purpose | Tool |
|---|---|
| Test framework | xUnit |
| Assertions | Shouldly |
| Property-based testing | CsCheck |
| Snapshot / approval tests | Verify |
| Fake time | `FakeTimeProvider` (Microsoft.Extensions.TimeProvider.Testing) |
| Integration with real infrastructure | Testcontainers for .NET (Mosquitto, TimescaleDB) |
| End-to-end across services | Aspire.Hosting.Testing (`DistributedApplicationTestingBuilder`) |
| Architecture rules | NetArchTest (or ArchUnitNET) |
| Mutation testing | Stryker.NET |
| Coverage | coverlet + ReportGenerator |
| Benchmarks | BenchmarkDotNet (with `MemoryDiagnoser`) |
| Protobuf breaking-change checks | `buf breaking` |

### Test categories

Every test is tagged with `[Trait("Category", "...")]` so CI can run the categories separately.

The last two rows are **not** traits and no test carries them: performance is enforced by
`Sim.Benchmarks` under BenchmarkDotNet, the allocation gate (`scripts/check-benchmark-allocations.sh`)
and the stored-baseline regression comparison, and mutation by `scripts/mutation.sh`. `ci.yml` still
excludes `Category=Performance` from the push tier as a guard for the day a trait-tagged performance
test is added - it currently matches nothing.

| Category | What it proves | When it runs |
|---|---|---|
| `Unit` | A single function or model behaves correctly | Every push |
| `Property` | Invariants hold for thousands of generated inputs | Every push |
| `Conservation` | Energy and mass balances close exactly | Every push |
| `Analytical` | Models match known closed-form answers | Every push |
| `Golden` | Fixed-seed scenarios still produce the recorded outputs | Every push |
| `Determinism` | Same seed → identical bytes, across runs and thread counts | Every push |
| `Equivalence` | Event-driven engine matches the reference engine | Every push (small), nightly (large) |
| `Metamorphic` | Changing an input in a known way changes the output in the expected direction | Every push |
| `Statistical` | Random behaviors match their target distributions | Every push (small samples), nightly (large) |
| `Integration` | Services work with real MQTT / Timescale in containers | Every PR |
| `EndToEnd` | The full Aspire app starts and data flows through it | Every PR |
| `Architecture` | Project dependency rules are respected | Every push |
| `Contract` | Messages round-trip, stay backward compatible, survive malformed input | Every push |
| `Validation` | Simulated city matches real-world load shapes and sanity ranges | Nightly |
| Performance (BenchmarkDotNet) | Throughput and allocation targets hold; no regressions | Smoke on every PR, full nightly |
| Mutation (Stryker) | The tests actually catch bugs | Nightly on core model projects |

### Rules

- **Every PR includes tests** for what it changes. Reviewers reject PRs without them.
- **Every physical model ships with three kinds of test:** an analytical test (known answer), a property test (invariants), and a conservation test (energy/mass balance).
- **Every bug fix starts with a failing test** that reproduces it.
- **Golden files are never updated silently.** Updating them needs an explicit command and a PR note explaining why the outputs changed.
- **Coverage gate:** core model projects (`Sim.Core`, `Sim.Grid`, `Contracts`) stay at or above a set line and branch coverage. Coverage is a floor, not the goal; mutation score is the stronger signal.
- **Mutation score gate** on `Sim.Core` and `Sim.Grid`, raised over time.
- **Zero-allocation gate:** step kernels must show zero allocations per step in BenchmarkDotNet.
- **Performance regression gate:** CI fails if a tracked benchmark slows down more than a set threshold against the stored baseline.
- **No `Thread.Sleep` or wall-clock time in tests.** Use `FakeTimeProvider` or sim time.
- **No randomness in tests without a fixed seed.** Property tests log their seed on failure so the case can be replayed.

### Shared test infrastructure (`Tests.Shared`)

- **`TestCityBuilder`**: a fluent builder for tiny hand-specified cities, e.g. "3 homes on 1 transformer; home 2 has a 10 kWh battery".
- **Generators** for CsCheck: valid homes, devices, weather traces, scenarios and messages.
- **Assertions** for tolerance comparison of trajectories and totals.
- **Golden file helpers**: run a scenario, hash state at checkpoints, compare to stored hashes and stored CSV traces.
- **Container fixtures** for Mosquitto and TimescaleDB, shared across integration tests.

---

## Phase 0 — Foundations

Goal: a skeleton where every service starts, connects and passes a fake message end to end, with conventions fixed and test infrastructure in place before model code is written.

### 0.1 Repository and build

- [x] Create `SpokaneVpp.sln` with the project layout below.
- [x] `Directory.Build.props`: nullable enabled, warnings as errors, shared `LangVersion`, deterministic builds.
- [x] `Directory.Packages.props`: central package management for all NuGet versions.
- [x] `.editorconfig` with formatting and analyzer rules; `dotnet format --verify-no-changes` in CI.
- [x] Enable .NET analyzers at a strict level.

```
SpokaneVpp.sln
├─ src/
│  ├─ Contracts            shared protobuf messages + conventions
│  ├─ Sim.Core             homes, thermal, devices, occupants, RNG, engines
│  ├─ Sim.Grid             substations → circuits → transformers, limits
│  ├─ Sim.Weather          historical + synthetic weather
│  ├─ Sim.CityBuilder      offline tool that builds the city file
│  ├─ Sim.Host             clock, scenario runner, publisher
│  ├─ Market.Sim           (stub in Phase 0/1)
│  ├─ Vpp.Ingest           (stub in Phase 0/1)
│  ├─ Dashboard            (stub in Phase 0/1)
│  ├─ ServiceDefaults      OpenTelemetry, health checks, shared config
│  └─ AppHost              .NET Aspire orchestration
├─ tests/
│  ├─ Tests.Shared
│  ├─ Contracts.Tests
│  ├─ Sim.Core.Tests
│  ├─ Sim.Grid.Tests
│  ├─ Sim.Weather.Tests
│  ├─ Sim.CityBuilder.Tests
│  ├─ Sim.Host.Tests
│  ├─ Integration.Tests
│  ├─ EndToEnd.Tests
│  └─ Architecture.Tests
├─ benchmarks/
│  └─ Sim.Benchmarks
├─ scenarios/              scenario files (JSON/YAML)
├─ data/                   raw inputs (git-ignored) + build scripts
└─ docs/
   └─ decisions/           decision records
```

**Tests:**
- [x] `Architecture.Tests` enforce dependency rules:
  - `Contracts` depends on nothing in the solution.
  - `Sim.*` never references `Vpp.*`, `Market.*` or `Dashboard`.
  - `Vpp.*` never references `Sim.*`; it only talks through `Contracts`.
  - `Sim.Core` doesn't reference MQTT, ASP.NET or database packages.

### 0.2 CI pipeline

- [x] GitHub Actions workflow on push / PR: restore → build → format check → unit, property, analytical, golden, determinism, contract and architecture tests → coverage report. (`ci.yml`: `--locked-mode` restore, `dotnet format --verify-no-changes`, the push tier as four `--filter-not-trait` exclusions, then `coverage.sh … Release`. The exclusion form is deliberate - `Category` alone cannot express "small on push, large nightly", see the step comment.)
- [x] PR workflow adds: integration tests (Testcontainers), end-to-end tests (Aspire testing), benchmark smoke run. (`ci.yml` jobs `docker-tests` and `benchmark-smoke`; both also run on pushes to `develop`/`main`, and both paths are confirmed on real runners - see `AGENTS.md`.)
- [x] Nightly workflow: full benchmarks with regression comparison, Stryker mutation testing, large equivalence, statistical and validation suites. (`nightly.yml`: all-category suite, Spokane city validation, Avista demand comparison, full-city engine equivalence, and a `mutation` job gating both model assemblies at the 75% break threshold.)
- [x] Publish coverage, mutation and benchmark reports as build artifacts. (Four uploads: `coverage`, `mutation-report`, `benchmarks-nightly`, `benchmark-smoke`, plus the plotted `spokane-demand-validation` and `spokane-engine-equivalence` reports.)
- [x] `buf breaking` for every change to `.proto` files. **Baseline deliberately differs from this line's original wording ("against `main`"):** `proto.yml` compares a pull request against its base branch and a push against the pushed branch's previous commit, because naming a branch on a push would compare that branch against itself and never fail. Feature work merges into `develop`, so a fixed `main` baseline would also be the wrong question - consistent with `AGENTS.md`'s develop-centric flow.

### 0.3 Conventions (write as decision records)

- [x] **Sign convention**: positive kW = drawing from the grid; negative = exporting.
- [x] **Units**: kW, kWh, °C. No other units inside the system.
- [x] **Time**: sim time as `long` seconds since a fixed epoch, carried in every message. Never wall-clock time in sim logic.
- [x] **Step sizes**: 1 s device physics (reference engine); 5 min market/meter intervals.
- [x] **IDs**: `uint` IDs in messages; registry maps IDs to metadata.
- [x] **Hierarchy**: device → home (meter) → transformer → circuit (= sim region) → substation.
- [x] **Number types**: `float` for state; `double` for long-running accumulators (energy totals, ledgers).
- [x] **Randomness**: counter-based RNG (see 1.5).
- [x] **Telemetry**: report-by-exception plus heartbeat, batched per region.

**Tests:**
- [x] Unit tests for unit/sign helper functions (e.g. `ToGridImportKw`, interval energy from power).
- [x] Property test: converting power → energy → average power round-trips within tolerance.

### 0.4 Contracts

- [x] `.proto` definitions for:
  - `DeviceInfo` (static metadata, enrollment terms)
  - `DeviceReading` / `TelemetryBatch` (per-region batches with sequence numbers)
  - `MeterInterval` (per-home interval import/export energy — what settlement will use)
  - `DispatchCommand` / `DispatchAck`
  - `ClockState`
  - `GridConstraint` (circuit-constrained flag for the future utility agent)
- [x] MQTT topic layout constants: `sim/clock`, `sim/registry`, `sim/{circuit}/telemetry`, `sim/{circuit}/meters`, `sim/{circuit}/acks`, `sim/{circuit}/constraints`, `vpp/dispatch/{circuit}`, `vpp/progress`.
- [x] Serializer helpers with pooled buffers (no per-message allocations on hot paths).

**Tests (`Contract` category):**
- [x] Property: every message type round-trips through serialize → deserialize unchanged.
- [x] Verify snapshots of the serialized byte layout for representative messages, so format changes are visible in review.
- [x] Backward compatibility: messages serialized by the previous version still deserialize (plus `buf breaking` in CI).
- [x] Fuzz: random and truncated byte arrays never crash the deserializer; they produce a clear error.
- [x] Topic helpers produce and parse topics correctly for all ID ranges.

### 0.5 Sim time

Built, then removed because no service ran on it (decision [0099](docs/decisions/0099-no-simulation-clock.md)).

- [x] `SimTimeProvider : TimeProvider` that follows `ClockState` messages.
- [x] Clock modes: real time, ×N, as fast as possible, paused, single step.

**Tests:**
- [x] Unit: each clock mode advances correctly, driven by `FakeTimeProvider`.
- [x] Unit: pause/resume and speed changes never make time go backwards.
- [x] Property: for any sequence of clock commands, sim time is monotonic.
- [x] Unit: timers scheduled against `SimTimeProvider` fire at the correct sim time at any speed.

### 0.6 Aspire orchestration

- [x] `AppHost` with Mosquitto and TimescaleDB containers, plus `Sim.Host`, `Market.Sim`, `Vpp.Ingest` and `Dashboard` as stubs.
- [x] `ServiceDefaults`: OpenTelemetry traces + metrics, health checks, structured logging.
- [x] Stub `Sim.Host` publishes a fake `TelemetryBatch` each interval; stub `Vpp.Ingest` receives and logs it.

**Tests:**
- [x] `Integration`: publish/subscribe round trip through a real Mosquitto container.
- [x] `EndToEnd`: start the whole AppHost with `DistributedApplicationTestingBuilder`, wait for health, assert that a batch published by the sim is received by ingest.
- [x] `EndToEnd`: a trace spans sim publish → ingest receive.

### 0.7 Test infrastructure

- [x] `Tests.Shared` with `TestCityBuilder`, CsCheck generators, tolerance assertions, golden-file helpers and container fixtures (see [Shared test infrastructure](#shared-test-infrastructure-testsshared)). The deferrals [0036](docs/decisions/0036-test-city-builder-deferred.md) recorded are closed: `TestCityBuilder.cs` and `CityGenerators.cs` landed with 1.1, and `WeatherGenerators.cs` with 1.8. **The scenario generator is deliberately cut, not deferred:** `ScenarioDefinition` lives in `Sim.Host`, which *consumes* `Tests.Shared`, so generating it here would invert the layering. `Sim.Host.Tests` owns scenario coverage instead, with `Unit`, `Equivalence` and `Determinism` tests over real scenario files - which is where a scenario generator's value was, and it is already collected.
- [x] `Sim.Benchmarks` project with a placeholder benchmark wired into CI and a stored baseline.
- [x] Stryker.NET config for `Sim.Core` and `Sim.Grid`, with a 75% break threshold for both. `Sim.Core` previously measured 79.85% across three test projects ([0037](docs/decisions/0037-mutation-and-coverage-gates.md)). Phase 1.9 activated the `Sim.Grid` gate and measured 94.74% ([0046](docs/decisions/0046-rated-grid-loading.md)).
- [x] Coverage thresholds configured.

### Phase 0 done when

- [x] `dotnet run --project src/AppHost` brings everything up healthy. **Verified 2026-12-10** once the dev certificate was trusted (it previously hung at "Trusting certificates..."): both containers and all four services start, and all eight resources reach Ready with nothing unhealthy. Verifying it found that Aspire health-checks a project resource only when told to - all four services and mosquitto logged "has no health checks to monitor", so the criterion was unenforced rather than false. `WithHttpHealthCheck` now gates each service, probed by pointing it at a nonexistent path (the four services then never reach Ready).
- [x] The stub sim's batch reaches the stub ingest, visible as a trace in the Aspire dashboard. **Verified 2026-12-10** to delivery, not to eyeballs: `sim-host` publishes 40-byte batches on `sim/1/telemetry`, both it and `vpp-ingest` are connected as MQTT **5** clients, the live message carries a W3C `traceparent` user property (decision [0034](docs/decisions/0034-mqtt-trace-propagation.md)), and all four services hold open OTLP connections to the dashboard's ingest port. The dashboard UI itself was not viewed - no browser automation was available - so "visible as a trace" rests on the trace being produced and exported, plus the `EndToEnd` test that asserts the batch reaches ingest.
- [x] All Phase 0 test categories run green in CI. Six categories exist today - `Unit`, `Property`, `Contract`, `Architecture`, `Integration`, `EndToEnd` - and CI runs all six: the push-tier job excludes only `Integration`, `EndToEnd`, `Validation` and `Performance`, and the Docker job runs the first two. `Validation` and `Performance` are nightly by design (see the category table).
- [x] Decision records exist for every convention in 0.3. All nine map one-to-one: sign [0001](docs/decisions/0001-sign-convention.md), units [0002](docs/decisions/0002-units.md), time [0003](docs/decisions/0003-sim-time.md), step sizes [0004](docs/decisions/0004-step-sizes.md), IDs [0005](docs/decisions/0005-ids.md), hierarchy [0006](docs/decisions/0006-hierarchy.md), number types [0007](docs/decisions/0007-number-types.md), randomness [0008](docs/decisions/0008-randomness.md), telemetry [0009](docs/decisions/0009-telemetry.md).

---

## Phase 1 — Simulation

Goal: a deterministic, validated simulation of a Spokane-scale city that publishes realistic per-device telemetry, plus an event-driven engine proven equivalent to the reference engine and able to reach 1,000,000 homes.

Workstreams are listed in rough dependency order.

### 1.1 Synthetic city builder (unblocks engine work)

- [x] `Sim.CityBuilder` generates a random synthetic city from parameters: home count, circuits, transformers per circuit, homes per transformer, device adoption rates, seed. (Home count is authoritative and the rest are capacity; `SubstationCount` added, since 1.1's own property test needs it. See [0038](docs/decisions/0038-city-generation.md).)
- [x] Homes sorted by circuit, then transformer, so each region is a contiguous range in every array.
- [x] Versioned binary city file format that loads directly into arrays. (Model and format live in `Sim.Core`, which the engine loads; only generation is in the tool.)
- [x] TestCityBuilder and CsCheck city, home, device and weather-trace generators in Tests.Shared. The weather generator landed in 1.8. See [0036](docs/decisions/0036-test-city-builder-deferred.md).

**Tests:**
- [x] Property: every home belongs to exactly one transformer, every transformer to one circuit, every circuit to one substation.
- [x] Property: region ranges are contiguous, non-overlapping and cover all homes.
- [x] Property: device adoption counts match the requested rates within tolerance. (4-sigma binomial bound; a 10% rate error is caught, verified by probe.)
- [x] Determinism: same parameters + seed → byte-identical city file.
- [x] Round trip: write → read → write gives identical bytes.
- [x] Versioning: loading a file with the wrong version fails with a clear error.

### 1.2 Reference engine skeleton (brute force, 1 s steps)

- [x] Struct-of-arrays state: home arrays plus one table per device type, each with `homeIdx[]`.
- [x] Fixed step order, documented in code and in a decision record ([0039](docs/decisions/0039-step-order-and-determinism.md)). 1.2 implemented steps 6 and 7, device wiring implemented steps 3 and 5, and the configured city applies dispatch in step 4, checks the grid in step 8, and publishes completed state in step 9. Weather sources and occupants supply steps 1 and 2.
  1. Sample weather
  2. Occupant events
  3. Local controllers choose device power
  4. Apply VPP dispatch overrides
  5. Integrate physics
  6. Compute home net load
  7. Aggregate to transformer → circuit → substation
  8. Grid checks
  9. Publisher decides what to report
- [x] `Parallel.For` over regions; each region writes only its own ranges. (Region boundaries must align with transformers, validated; circuit and substation roll-up is serial and in index order, which is what makes results thread-count independent - see [0039](docs/decisions/0039-step-order-and-determinism.md).)
- [~] Zero allocations inside the step loop. **Partial, measured, and now an accepted exception rather than a deferral.** The step kernel allocates **0 B**; `Parallel.For` allocates **2,483 B per call**, so the parallel path is not allocation-free. This was deferred to 1.15, and **1.15 closed without taking it** - recorded here rather than quietly dropped. Accepted because the cost is *per call, not per home*: it does not grow with the city (0.025 B per home at 100,000), the single-region and single-thread paths skip `Parallel.For` entirely, and the event engine - now the default - takes far fewer steps than one per second. The fix is persistent fork-join workers with barriers in both engines, which rewrites the parallel path that the bit-identical-across-thread-counts guarantee rests on; that is not a change to make for gen0 garbage. `scripts/check-benchmark-allocations.sh` names `ParallelStep` as an explicit exception, so the gate states the fact rather than hiding it. See [0039](docs/decisions/0039-step-order-and-determinism.md).

**Tests:**
- [x] Unit: a home with no devices has net load equal to its base load.
- [x] Conservation (property): every tick, each home's net load equals the sum of its components (with signs).
- [x] Conservation (property): transformer totals = sum of their homes; circuit totals = sum of transformers; substation = sum of circuits.
- [x] Determinism: same seed with 1, 2, 4 and N threads → identical state hashes at every checkpoint. (A **probabilistic** backstop: caught an injected cross-region race on 2 runs in 3, and in-process repetition measurably did not help. The structural guarantee is the real protection - see [0039](docs/decisions/0039-step-order-and-determinism.md).)
- [x] Metamorphic: splitting a circuit into two regions doesn't change any home's trajectory or the combined totals.
- [x] Benchmark: step kernel with `MemoryDiagnoser` shows zero allocations. (Kernel 0 B; the `Parallel.For` path's 2,483 B is a named exception in the allocation gate.)

### 1.3 Thermal model and HVAC

- [x] One-resistance, one-capacitance (1R1C) thermal model per home using the exact exponential update. (Exact rather than Euler so that step size is a performance choice and not a correctness one - 1.12 and 1.14 may take much longer steps. See [0040](docs/decisions/0040-thermal-model-and-hvac.md).)
- [x] Thermostat with deadband and schedules (including setbacks). (A setback is a schedule window with a lower setpoint, not a separate concept, which is what makes recovery detectable. DST is deliberately not modelled - see [0040](docs/decisions/0040-thermal-model-and-hvac.md).)
- [x] Heat pump: efficiency (COP) falls and capacity shrinks with outdoor temperature; backup resistance heat below a cutoff and during setback recovery. (Backup engages on **droop** rather than on a schedule transition; the first version defined required heat as holding heat and a 3 °C setback took **16 hours** to recover - see [0040](docs/decisions/0040-thermal-model-and-hvac.md).)
- [x] Gas furnace / electric resistance / AC variants, driven by the home's archetype. (Four archetypes; equipment is on/off unless it genuinely modulates, which matters because modulating-to-load would have made the deadband test vacuous.)

~~**Not wired into the engine yet.**~~ **WIRED** — the engine now drives this model every step. `City` carries a per-home archetype index (city file format **version 2**), `SimState` carries per-home indoor temperature and thermostat mode, and the reference engine's steps 3 and 5 call `HomeThermalStep`. See [0043](docs/decisions/0043-engine-wiring.md).

**Tests:**
- [x] Analytical: with constant inputs, temperature converges to T_out + Q·R. (The one analytical test an Euler implementation also passes, because Euler converges to the same limit - noted in the test so its passing is not read as evidence the update is exact.)
- [x] Analytical: exact update matches the closed-form solution at any step size. (Expressed as composition - N steps of dt equal one step of N·dt - because comparing against a re-typed copy of the implementation's own formula proves nothing. Two rows originally used one step and asserted nothing; caught by the Euler probe.)
- [x] Analytical: a fine-step Euler integration converges to the exact update as the step shrinks. (Asserts the error *ratio* falls with step size, not just a bound, plus that the finest run lands on the right value.)
- [x] Property: indoor temperature never moves past the target the physics allows (no overshoot from the update itself).
- [x] Property: with HVAC off, indoor temperature moves monotonically toward outdoor temperature.
- [x] Unit: thermostat holds temperature within its deadband in steady weather. (All four archetypes, and asserts the home actually sweeps its band rather than sitting still, which is the vacuity an output-matches-load design would have introduced.)
- [x] Unit: backup heat engages below the cutoff and during recovery, and not otherwise. (All three clauses, the negative one included.)
- [x] Metamorphic: colder outdoor temperature never reduces heating energy; hotter never reduces cooling energy.
- [x] Metamorphic: better insulation (higher R) never increases HVAC energy for the same weather and setpoints.
- [x] Golden: a single home's 48-hour trajectory under a fixed weather trace matches the stored CSV. (Physical sanity is asserted **before** the comparison, which is what caught the recovery bug; a golden alone would have frozen it. The trace was self-fulfilling until the output directory was wiped - see [0040](docs/decisions/0040-thermal-model-and-hvac.md).)

### 1.4 Devices

Every device model takes its driving input rather than modelling it, the same split 1.3 used for outdoor temperature: irradiance from **1.8**, arrival/departure and hot-water draws from **1.6**, randomness from **1.5**. See [0041](docs/decisions/0041-device-models.md).

The reference engine drives all device models. The battery and water heater integrate state in step 5, and the EV charger follows the commute sessions supplied by 1.6. See [0043](docs/decisions/0043-engine-wiring.md) and [0044](docs/decisions/0044-household-occupancy.md).

#### Battery
- [x] State of charge, charge/discharge power limits, round-trip efficiency, reserve floor. (Losses are charged on the way in **and** out, which is what PLAN's own conservation test specifies; the intermediate state of charge differs from applying a single round-trip figure, and that state is what a dispatch reads.)
- [x] Modes: self-consumption, backup, VPP dispatch. (Dispatch is clamped by the same limits as any other request rather than being a privileged path - what [0039](docs/decisions/0039-step-order-and-determinism.md)'s step 4 relies on - and curtailment is reported, not discarded.)

**Tests:**
- [x] Conservation (property): energy in × charge efficiency − energy out ÷ discharge efficiency = change in stored energy. (**Found a real energy-creation bug:** the reserve-floor clamp raised the state of charge of a battery sitting below its floor, inventing 1.34 kWh at zero metered power.)
- [x] Property: state of charge always stays within [reserve floor, capacity].
- [x] Property: power never exceeds rated limits.
- [x] Unit: a discharge command at a full battery delivers exactly the rated power until the reserve floor, then stops.
- [x] Metamorphic: doubling capacity never reduces the energy deliverable in a dispatch window. (Carries a **strictness guard**: monotonicity alone is satisfied by a constant, and a capacity-blind implementation passed the first version - see [0041](docs/decisions/0041-device-models.md).)

#### EV charger
- [x] Arrival/departure times, energy needed, charger level, plugged-in state, departure deadline. (Arrival and departure are inputs from 1.6; the model owns charging and the slack a dispatch can spend.)

**Tests:**
- [x] Property: energy delivered never exceeds what the vehicle needs.
- [x] Property: charging only happens while plugged in.
- [x] Unit: with no interference, the vehicle meets its departure target.
- [x] Unit: pausing charging during a dispatch still meets the departure target when enough time is left. (Asserted both ways: a four-hour pause on a 13-hour dwell still leaves the driver full, and with almost no slack the pause is **refused**.)

#### Solar (PV)
- [x] Irradiance × capacity × derate, inverter clipping, smoke and snow-cover factors. (Smoke and snow stay **separate** factors: one is a correlated city-wide loss, the other a per-roof cutoff, and that distinction is the whole question when sizing reserve.)

**Tests:**
- [x] Property: output is never negative and never exceeds inverter rating. (PV power is signed negative because it exports, so the property is that it never *imports*.)
- [x] Unit: zero output at night.
- [x] Metamorphic: smoke or snow factors never increase output. (Same strictness guard as the battery's.)

#### Water heater
- [x] Tank temperature, draw schedule, resistance or heat-pump water heater. (**One well-mixed node**, not a stratified tank: it answers energy over minutes and hours, which is what a VPP dispatches on, and will understate the moment a shower runs cold. Stated in [0041](docs/decisions/0041-device-models.md) rather than hidden.)

**Tests:**
- [x] Conservation: heat added − heat drawn − standby loss = change in tank energy.
- [x] Property: tank temperature stays within safe limits.
- [x] Unit: tank recovers to setpoint after a draw within the expected time for its element size. (Expected time is derived from element and tank size, and bounded from **both** sides - heat cannot arrive faster than the element delivers it.)

#### Base load
- [~] Non-flexible appliance load, validated against real demand, plus noise. **Requirement changed: "from ResStock profiles" is no longer the acceptance test, measured demand is.** `BaseLoadProfile.TypicalResidential` remains a documented synthetic stand-in shaped like a published residential curve, **not** a ResStock extract - `data/resstock.py` reads Spokane's ResStock *thermostat setpoints*, not appliance timeseries, so 1.7's ResStock work did not supply this and no appliance profile was ever ingested. What changed is that 1.13 now validates the resulting load shape directly against Avista's EIA-930 demand (January 2024 correlation 0.906, median daily peak error 1 hour, 16,767.84 kWh per home per year), which is stronger evidence of realism than provenance would be. **Left `[~]`, not ticked**, because the provenance the line originally asked for is genuinely absent: real ResStock hourly appliance profiles are still a data change anyone may make, and would supersede these numbers.

**Tests:**
- [x] Statistical: daily energy over many homes matches the profile mean within tolerance. (Plus a noiseless single-home integration check, which is the one with teeth - a mean over many homes converges neatly on the wrong number if the shape is scaled by a wrong constant, and that is exactly the bug it caught.)
- [x] Property: base load is never negative. (A consequence of the design - noise is a fraction strictly below 1 of the instantaneous value - not a clamp applied afterwards.)

### 1.5 Randomness

- [x] Counter-based RNG (Philox-style): each value is a pure function of (global seed, home ID, stream/event type, sim time, draw index). **Philox-4×32-10**, settling the algorithm choice [0008](docs/decisions/0008-randomness.md) left open — see [0042](docs/decisions/0042-philox-counter-based-rng.md). The "stream/event type" coordinate is the `DrawPurpose` enum (CA1711 reserves the `Stream` suffix); its numeric values are a contract, so append but never reorder.
- [x] Helpers for uniform, normal, exponential and categorical draws. (Normal uses **Box-Muller, not a ziggurat**: a ziggurat is rejection-based, so the number of uniforms consumed would depend on the values drawn, which destroys the fixed-coordinate property the whole design rests on.)

**Tests:**
- [x] Determinism: same inputs always give the same value, in any call order. (Forwards, backwards, shuffled, and concurrent against serial. Exact, not probabilistic — unlike 1.2's thread-count test.)
- [x] Independence: changing one home's ID or one stream doesn't change any other home's values. (Plus: every coordinate must actually change the value, since a generator ignoring the draw index would pass everything else.)
- [x] Statistical: uniform output passes chi-square and Kolmogorov–Smirnov tests over large samples; derived distributions match their parameters. (100,000 draws, three coordinate regions each; critical values stated with their confidence level rather than tuned. Deterministic, so they cannot be flaky.)
- [x] Known-answer tests against published reference vectors for the chosen algorithm. **The only test that can tell Philox from not-Philox:** with the key schedule wrong, all 3 vectors fail while all 18 determinism and statistical tests still pass. See [0042](docs/decisions/0042-philox-counter-based-rng.md).

### 1.6 Occupants

- [x] Household schedule types (9-to-5, shift work, work-from-home, retired) with random variation.
- [x] Override probability rises with discomfort; opt-out probability rises with event length and discomfort.
- [x] Vacations and away periods.

The reference engine consumes occupant heat gains, hot-water draws and commute-based EV sessions.
Profile targets are synthetic. The VPP dispatch path will consume override and opt-out decisions in
Phase 3. See [0044](docs/decisions/0044-household-occupancy.md) for model limits and the city-file change.

**Tests:**
- [x] Statistical: arrival/departure time distributions match their targets.
- [x] Statistical: across a large population, override and opt-out rates match the configured curves.
- [x] Metamorphic: more discomfort never lowers the override probability.
- [x] Unit: an away household generates no occupant-driven events.

### 1.7 Real Spokane city builder

- [x] Ingest Census ACS tract data for units in structure, year built, heating fuel and tenure. See [Spokane source data](data/README.md) for the city-boundary weighting.
- [x] Sample NREL ResStock archetypes for Spokane's PUMAs, weighted to match ACS tract totals. The four assigned household margins match in each tract. The audit recomputes proxy flags and reports the donor distributions at comparable source detail.
- [x] Ingest NOAA Global Hourly weather for Spokane International (KGEG) and NREL NSRDB solar irradiance. The 2021 outputs contain UTC temperature observations and hourly mean GHI.
- **Cut: OpenStreetMap building footprints for home locations.** Was optional, and nothing consumes a home's coordinates: the hierarchy ([0006](docs/decisions/0006-hierarchy.md)) places a home by transformer, not by position, and 1.9's loading checks are topological. Footprints would be presentation for a map this project does not have. Revisit only if geographic output is added.
- [x] Size synthetic substations, circuits and transformers to the assigned design peaks. The Spokane package contains the version 4 binary city with synthetic occupancy schedules, donor thermostat profiles, household data, and ratings.
- [x] Source download and normalization scripts in `data/`. Inputs are cached and git-ignored, and normalized outputs rebuild offline.

**Tests:**
- [x] Statistical: assigned structure, heating fuel, vintage and tenure margins match the ACS targets. Donor samples follow PUMA weights when support is comparable. The full audit reports the remaining tract donor differences.
- [x] Unit: parsers handle the pinned real formats, missing values and edge cases. Verify snapshots a parsed donor and its calibrated assignments.
- [x] Property: transformer, circuit and substation sums stay within 80% of each planning rating.
- [x] Determinism: the same raw inputs and seed produce an identical city file and identical household and grid records.
- [x] Validation (nightly): audit both independently generated packages and the 97,446 household total. All 71 tract counts and detailed ACS margins match. See the [validation script](scripts/validate-spokane.sh).

### 1.8 Weather

- [x] Load historical KGEG temperature and NSRDB irradiance on the scenario clock.
- [x] Synthetic heat dome, four-day Arctic cold snap and wildfire smoke week.
- [x] Sky conditions for synthetic weather: clear, thin, broken and three severities of overcast, with cloud shadows that differ by home ([0082](docs/decisions/0082-sky-conditions.md)).
- [x] Interpolate on each source time grid and sample once per reference-engine step.
- [x] CsCheck generator for weather traces in `Tests.Shared`.

See [0045](docs/decisions/0045-weather-sampling.md) for source interpretation, time bounds and overlay parameters.

**Tests:**
- [x] Unit: interpolation reproduces the source values at source timestamps.
- [x] Property: interpolated values stay within neighboring source values.
- [x] Unit: synthetic overlays apply only within their time windows.
- [x] Golden: the heat-dome trace matches its stored version.

### 1.9 Grid layer

- [x] Load ratings for transformers, circuits and substations from the Phase 1.7 sidecar and validate them against the city topology.
- [x] Track loading percent and cumulative overload-minutes for both import and export at all three levels.
- [x] Publish `GridConstraint` when a circuit exceeds its own rating or clears it. See [0046](docs/decisions/0046-rated-grid-loading.md).
- **Cut: detailed OpenDSS power flow on sample circuits for voltage checks.** Was optional. The grid layer answers *thermal* loading - overload-minutes against ratings - which is what a VPP dispatch is constrained by and what 1.9 shipped and gated. Voltage is a different question needing per-phase impedances and conductor geometry the synthetic topology does not carry, so an OpenDSS run would compute precise voltages from invented line data. See [0046](docs/decisions/0046-rated-grid-loading.md).

**Tests:**
- [x] Unit: loading percent and overload-minute counters are correct for hand-built load traces.
- [x] Property: overload-minutes never decrease over a run and only increase while over the rating.
- [x] Unit and Mosquitto integration: constraint messages are published on entering and leaving the constrained state, with no repeated messages while it persists.
- **Cut with it: the conditional OpenDSS voltage integration test.** Its "if OpenDSS used" condition is now settled as no.

### 1.10 Communications and faults

- [x] Per-device latency distribution, drop probability, multi-hour outages and stale readings.
- [x] Per-device vendor profiles for slow ramps, rejecting exports below the charge threshold, and late acknowledgements.
- [x] The simulator receives commands, applies link delay, decides accept/reject/partial, ramps battery power, and delivers acknowledgements. See [0047](docs/decisions/0047-device-communications.md) for model support and the MQTT boundary.

**Tests:**
- [x] Statistical: observed drop rate and latency distribution match configured values for telemetry and command round trips.
- [x] Unit: a device in an outage sends nothing and acknowledges nothing until the outage ends.
- [x] Unit: each vendor quirk behaves as configured, including export rejection below the charge threshold.
- [x] Property: every command gets at most one acknowledgement and acknowledgements reference valid command IDs.
- [x] Property: a device never reaches a setpoint faster than its ramp rate allows.
- [x] Determinism: command outcomes and metered power match across thread counts.

### 1.11 Telemetry publisher

- [x] Per-type change thresholds and a heartbeat, with tighter thresholds and shorter heartbeats under dispatch.
- [x] One telemetry batch per circuit per simulated second and a five-minute meter interval for every home.
- [x] Hold the unacknowledged output, retry without re-stepping, and expose publish lag.
- Design and city host settings are recorded in [0048](docs/decisions/0048-telemetry-publisher.md).

**Tests:**
- [x] Property tests cover threshold crossings and heartbeats with an ideal device link.
- [x] Property tests verify unique device readings within a batch and gapless circuit sequences.
- [x] Conservation tests match import and export intervals to each home's net power integral over two consecutive windows.
- [x] Unit tests verify reporting during dispatch, including one-second commands, and after dispatch clears.
- [x] A Mosquitto integration test holds an acknowledgement, observes lag and verifies every telemetry and meter batch in order.
- [x] The reconstruction test keeps subscriber state within the threshold at each sampling boundary with timely delivery. A simulated loss or broker delay can make a reading stale.

### 1.12 Clock, scenarios and snapshots

- [x] JSON scenarios specify start time, weather and overrides, adoption, dispatch, and seed.
- [x] The host applies scripted events at their simulation boundary and publishes completed clock state.
- [x] Periodic completed-step checkpoints restore the simulation and pending output. A branch may change future events.
- See the [scenario guide](docs/scenarios.md) and [checkpoint decision](docs/decisions/0049-scenarios-and-checkpoints.md).

**Tests:**
- [x] Unit: scenario files parse and validate; invalid files name the problem.
- [x] Unit: scripted dispatch fires at the same simulation second at four clock speeds. Live ID collisions and unsafe branch ID reuse are rejected.
- [x] Determinism: uninterrupted and restored runs emit identical output and finish with identical snapshot bytes.
- [x] Round trip: snapshot → restore → snapshot gives identical bytes.
- [x] Unit: a branch with a changed event diverges after that event takes effect.

### 1.13 Validation against reality

The [historical demand report](data/README.md#spokane-demand-validation) compares the seed-1
Spokane city with Avista's hourly EIA-930 demand. ResStock donor thermostat profiles eliminated
the shared recovery setting responsible for the cool-day June spike. The historical comparison
passes all six checks with the original thresholds. See [0050](docs/decisions/0050-spokane-thermostat-profiles.md).

- [x] Compare the normalized load shape of the simulated city with EIA-930 hourly demand for Avista's balancing area for June 2021 and January 2024.
- [x] Check annual kWh per home, daily peak timing, and the winter-to-summer peak ratio.

**Tests (`Validation` category, nightly):**
- [x] Correlation at least 0.50 in both periods. June 2021 measured 0.516 and January 2024 measured 0.906.
- [x] Median daily peak error at most four hours in each period. Measured two hours in June and one hour in January.
- [x] Annual household import within 50%–150% of the 2021 Washington Avista residential benchmark. Measured 16,768 kWh per home against 11,246 kWh per customer.
- [x] Write the results, figures and matched data to the nightly report artifact, including on a failed acceptance check.

### 1.14 Event-driven engine

The reference engine must pass its full suite before event-driven work starts.
The reference engine is the oracle for the [event-driven engine](docs/decisions/0051-event-driven-household-calendars.md).
Spokane keeps one-second appliance and meter samples. The event engine schedules the
household and device controls independently of that metering cadence. The full Spokane
comparison exercises scheduled controls on all 97,446 homes and 172 circuits.
Sim.Host defaults to the event engine and accepts an explicit reference engine in scenarios.

- [x] Per-region `PriorityQueue<int, long>` keyed by each home's next event time.
- [x] Calculate thermostat and equipment staging forecasts, battery-limit deadlines, EV departure and full-power deadlines, and household schedule changes.
- [x] Broadcast weather changes, expire cached thermal deadlines in one bulk pass, and recalculate the forecasts per region.
- [x] Apply timestamped dispatch and frequency broadcasts using the same simulation input boundaries. Device-specific dispatch retains link timing and precedence.
- [x] Transformer totals update by deltas with periodic recomputation. The engine rolls up circuits and substations in index order.

**Tests:**
- [x] `Equivalence`: check the same scenarios with both engines. Small cases run in push CI and the full-city job compares 15 complete Spokane checkpoints nightly.
- [x] Analytical: compare thermostat and EV deadlines with one-second stepping. Check battery limit forecasts against their worst-case rates.
- [x] Property: compare every metered boundary through weather, household, and grid-input changes in mixed-device cases.
- [x] Property: incremental transformer totals match direct household sums at the checked boundaries.
- [x] Unit: an unchanged home stays asleep until its next event or broadcast.
- [x] Determinism: compare complete checkpoints at different worker counts, including the full Spokane run.

### 1.15 Performance

- [x] BenchmarkDotNet suites for household and device steps, city integration, the publisher, and the event queue.
- [x] Live OpenTelemetry tick duration, home-step, controller event, publication, and publish-lag instruments.
- [x] Serial scale runs at 10,000, 100,000 and 1,000,000 homes for both engines. See the [stored city-scale baseline](benchmarks/baselines/CityScaleBenchmarks.md).
- [x] [Profiling guide](docs/profiling.md) for `dotnet-trace` and `dotnet-counters`.

**Tests:**
- [x] Zero-allocation assertions on serial step kernels and event-queue operations.
- [x] Regression gate against stored baselines in PR smoke and full nightly CI.
- [x] Throughput floors for both engines at each measured scale.
- [x] Bounded publish backlog and complete recovery during a simultaneous 10,000-device dispatch burst through Mosquitto.

### Phase 1 done when

[Acceptance scenarios and verification commands](docs/phase-one-acceptance.md)

- [x] The reference engine runs Spokane (~100,000 homes) through a heat-dome week and publishes valid batches end to end.
- [x] Every model has analytical, property and conservation tests, all green.
- [x] Determinism, golden and snapshot tests pass across thread counts.
- [x] The event-driven engine passes the full equivalence suite against the reference engine.
- [x] Validation suite shows the simulated load shape lines up with EIA-930 for the validation periods.
- [x] A 1,000,000-home run completes with publish lag under control.
- [x] Coverage and mutation-score gates are met on `Sim.Core` and `Sim.Grid`.

---

## Open questions

- Market framing for later phases: counterfactual "Spokane in an RTO" with imported RTO prices, or the utility running its own VPP? (Doesn't block Phase 0/1.)
- Whether smart thermostats count as qualifying devices under BAAJA-style rules: build it as a config toggle.
- How many real home batteries clear the 5 kW per-device threshold: research before setting adoption defaults.
- ~~OpenDSS through .NET bindings or a Python pandapower sidecar for detailed power flow.~~ **Resolved: neither.** Phase 1.9 scoped the grid layer to thermal loading, and both OpenDSS line items are cut above. Reopen only if voltage regulation becomes a question a later phase must answer, which would need real conductor data first.
