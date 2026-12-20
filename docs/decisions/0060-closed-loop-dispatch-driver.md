# 0060. Closed loop: a scheduled driver that dispatches on its own, and what it cannot prove yet

Status: Accepted
Date: 2026-12-19

## Context

`PLAN-phase2.md` 2.8 asks for the loop to close: something inside the VPP that decides *when* to
dispatch, not just how, so a target gets delivered without a human or test calling
`POST /dispatch/pool/{circuitId}` by hand every time. Before writing anything, `Sim.Host` turned
out to already carry a mature, Phase-1-era scenario system (`ScenarioFile`, `ScenarioDefinition`,
`CityRun`) that runs a rated city end to end, including subscribing to `vpp/dispatch/+` and
applying real `DispatchCommand`s via `CityRun.QueueCommand`. That system is sim-truth-side: it
answers "what does a dispatched device actually do to the grid," which this phase has no need to
rebuild. What's missing is the VPP-side half - the thing that decides a target is due and issues
it - so 2.8's scope is narrower than it first looked: one scheduled driver, not a second
simulation engine.

Naming deliberately avoids `Sim.Host`'s own vocabulary. A `DispatchSchedule` here is a VPP-side
plan of "dispatch this target to this circuit at this sim time" - not a `ScenarioFile`, which
describes an entire simulated city, weather, and grid. The two types live in different namespaces
and could not collide at compile time, but calling this one a "scenario" anywhere in the VPP's own
code or docs would read as if it were describing the city rather than reacting to it.

## Decision

**`ClockTracker` gains an `Advanced` event, raised once per accepted tick, after `Advance`'s
existing CAS loop succeeds.** Not raised for a dropped out-of-order delivery - the tracker already
distinguishes "accepted" from "ignored," and only an accepted advance should ever wake anything
downstream. Event-based rather than a poll: nothing else in `Vpp.Ingest` wants a fixed scan
interval decoupled from when the clock actually moves, and polling would either lag behind a fast
sim or busy-wait ahead of a slow one.

**`DispatchSchedule`/`DispatchScheduleEntry` are new, pure, JSON-loadable types**: a list of
`(CircuitId, TriggerSimTimeSeconds, TargetKw, DurationSeconds)` entries, sorted once at
construction, with `DueSince(simTimeSeconds, alreadyFiredCount)` returning every entry due that
has not already fired. `alreadyFiredCount` rather than a mutable "already fired" set keeps the
type itself stateless and trivially testable; the caller (the driver) is what tracks progress.
Loaded the same way `Sim.Host`'s own `ScenarioFile` loads - a plain `JsonSerializerOptions` with
`UnmappedMemberHandling.Disallow`, not a source-generated context - matching the established
convention rather than inventing a second one.

**`ClosedLoopDriver` subscribes to `ClockTracker.Advanced` and fires every entry `DueSince` returns
for the new time, in order, fire-and-forget.** Fire-and-forget because `Advanced` is a synchronous
event with no async handler support, so each firing's `Task` is launched and tracked internally
(`History`) rather than awaited inline; every exception inside a firing is caught and logged
(`CA1031` justified - a C# event has no way to propagate a handler's exception back to the
clock subscriber that raised it, and one bad firing must not take down the ones after it or the
subscriber that triggered them). Scanning *every* entry due by the new time, not just entries due
since the last tick processed, makes a comms outage free to handle: if no `sim/clock` message
arrives for a while, the next one that does still finds every entry that became due during the
gap, and fires them all, in trigger order, with no special-case code. Verified at both the
broker-free unit level (`ClosedLoopDriverTests`) and the real-broker `Integration.Tests` level
(`ClosedLoopTests.Comms_outage_mid_event_fires_every_overdue_entry_once_connectivity_resumes`).

**`DispatchPublisherService.DispatchToPoolAsync` is extracted from `POST /dispatch/pool/{circuitId}`'s
previously-inline logic, and both the HTTP endpoint and `ClosedLoopDriver` call it.** Before this
change, "is this circuit's pool dispatchable at all" was decided in exactly one place (the
endpoint's lambda in `Program.cs`); adding a second caller without extracting it would have meant
either duplicating that decision or letting the driver skip it. The refusal paths
(`NoEligibleDeviceOnCircuit`, `CircuitConstrained`/`AggregationIneligible`) return before ever
touching the MQTT client, which `ClosedLoopDriverTests` relies on to unit-test the driver's own
scheduling logic without a broker at all.

**Opt-in via `DISPATCH_SCHEDULE_PATH`, unset by default.** Mirrors 2.6's and 2.7's own
backward-compatible-default shape: an unset path registers neither `DispatchSchedule` nor
`ClosedLoopDriver`, `GET /closed-loop` reports `[]` rather than erroring, and every behaviour from
2.1-2.7 is unchanged. A caller should not need to know whether the feature is active to ask about
it, which is why the endpoint returns an empty array rather than 404.

## What this does not prove

2.8's own test list in `PLAN-phase2.md` asks for "the full Aspire app runs a short scenario
healthy end to end." That was not built, and the reason is worth recording rather than quietly
dropping: `Sim.Host`'s city mode (`CityRun`/`TelemetryPublisher.PublishCityAsync`) never publishes
a `Registry` message - it publishes `TelemetryBatch`, `ClockState`, and `GridConstraint`, but no
device ever gets announced to `sim/registry`. Wiring `AppHost` to run a real city scenario against
`vpp-ingest`'s closed loop would therefore prove nothing beyond what the driver's own unit tests
already prove: every device would be permanently unknown to `DeviceRegistry`, and every firing
would take the `NoEligibleDeviceOnCircuit` path regardless of what the schedule says. That gap is
pre-existing and belongs to `Sim.Host`'s Phase 1-era city mode, not to 2.8 - closing it means
teaching the city to publish its own device roster, which is unrelated to deciding when to
dispatch. Fixing it is out of scope here.

What *is* proven, against a real Mosquitto broker and the real `Vpp.*` pipeline components
(`RegistrySubscriber`, `ClockSubscriber`, `ConstraintSubscriber`, `TelemetrySubscriber`,
`PoolingEngine`, `Dispatcher`, `DispatchPublisherService`), is `Integration.Tests/ClosedLoopTests`:
a normal day achieving its full scheduled target, a peak event refusing a constrained circuit, and
a comms outage firing every overdue entry once connectivity resumes - the three behaviours 2.8
actually cares about, exercised through real MQTT messages rather than a synthetic city. That is
taken as satisfying 2.8's intent; the literal "through Aspire" wiring is a known, explicitly
flagged gap rather than an unexamined one.

## Consequences

- `RulesProfile.RtoBaaja2108 with { MinimumAggregationFacilities = 1, MinimumAggregationKw = 0.0 }`
  is used in `ClosedLoopTests` rather than either built-in profile as-is: `RtoBaaja2108` requires
  two facilities per pool, and `SpokaneToday` grants no wholesale market access at all, so neither
  works for a focused single-device test of loop mechanics. BAAJA's actual aggregation thresholds
  are already covered exhaustively in `Vpp.Rules.Tests`/`Vpp.Pooling.Tests`; relaxing only those
  two fields here keeps the test scoped to the closed loop, not a re-derivation of capacity rules.
- Whoever teaches `Sim.Host`'s city mode to publish a `Registry` (a natural follow-on, not
  undertaken here) unblocks a genuine Aspire-level closed-loop test for free - the driver and
  `DispatchSchedule` need no changes to support it, since they never assumed anything about how
  the registry gets populated.
- "Reduced to zero" (decision 0059) and the closed loop's own scheduled targets are the two inputs
  that will need reconciling once this lands against a real circuit with existing constraint
  vetoes; `DispatchToPoolAsync`'s single decision point is what makes that reconciliation possible
  in one place instead of two.
