# 0056. The eligibility engine's mapping from live state to `FacilitySnapshot`

Status: Accepted. Now a folder of `Vpp.Pooling` ([0100](0100-projects-hold-what-runs.md))
Date: 2026-12-19

## Context

`PLAN-phase2.md` 2.4 asks for an engine that "evaluates every device against the active
`RulesProfile`, continuously, as state and freshness change", with reason codes. `Vpp.Rules`
(2.0, decision 0052) already has the pure evaluators (`FacilityEligibility`,
`AggregationEligibility`) and the `FacilitySnapshot` they evaluate - but `Vpp.Rules` may
reference nothing but `Contracts` (`Architecture.Tests`'s `VppRules_references_nothing_but_contracts`),
so it cannot be the thing that builds a snapshot from `DeviceRegistry` and `FleetState`.
`FacilitySnapshot`'s own doc comment says as much: "2.2 and 2.3 own populating this... the rules
here never reach for a device themselves."

What was missing was that builder, plus something that calls it for every device, continuously.
Building it means deciding how seven `FacilitySnapshot` fields that have no direct counterpart in
`Contracts.V1.DeviceInfo` or `Vpp.Fleet.DeviceSnapshot` get their values. None of this is
configuration (`RulesProfile` already covers that); it is fact-finding about what the current
fleet and the current simulation actually support.

## Decision

A new project, `Vpp.Eligibility`, referencing only `Contracts`, `Vpp.Fleet` and `Vpp.Rules` - the
same bar `Vpp.Dispatch` is held to (decision 0055), for the same reason: an eligibility answer is
a pure function of (registry, fleet state, profile), and an infrastructure dependency would be
the first step toward it no longer being one.

`FacilitySnapshotBuilder.Build(DeviceInfo?, DeviceSnapshot?)` maps the two into a
`FacilitySnapshot`, or `null` when either input is missing (see below). `EligibilityEngine`
wraps a `DeviceRegistry` and a `FleetState` and evaluates one device or every device
`FleetState` currently has a reading for, against a supplied `RulesProfile` - no background
timer, same "pure function of (recorded readings, query time)" shape as `FleetState` itself
(decision 0054), so "continuously" means "recomputed whenever asked," not "ticked."

Field by field:

- **`BehindRetailMeter = true`, always.** Every device in this residential fleet sits behind a
  home's retail meter (decision 0006's hierarchy); nothing in `Contracts.V1` represents a
  facility outside it. Not a judgement call so much as the only value representable today.

- **`HasSettlementGradeMetering = true`, always.** Ingest meters every device the same way
  (decision 0053); there is no mixed-metering fleet modelled, so there is nothing to vary this
  on.

- **`DispatchableOnSignal = (Kind == DeviceKind.Battery)`.** This is the one field that is
  *not* "true, always," and the reason is concrete, not statutory: `Sim.Core`'s
  `DeviceCommunications` only allocates a dispatch-command table for `DeviceKind.Battery`
  (`_batteries[tableIndex] = table.Kind == DeviceKind.Battery ? new BatteryDispatch[...] : []`) -
  every other kind has no control path at all today. `FacilityEligibility`'s resource-type rules
  say an `EvCharger` is a named-eligible resource and a thermostat-flagged `HeatPump` or
  `WaterHeater` may be one too; this field says the simulation cannot yet act on a dispatch
  signal to any of them regardless. **This is a modelling gap, the same kind decision 0052
  already flagged for fuel cells and generators** - the statute would admit the resource type,
  the simulation does not yet implement a way to dispatch it, and the honest answer is
  "not dispatchable" rather than a fabricated "yes." Extending `Sim.Core`'s dispatch tables to
  other kinds is the fix, and this line must move when that happens.

- **`RatedKw = DeviceInfo.MaxDischargeKw`.** Decision 0052 read "deliver electricity" as the
  relevant direction for 2108's capacity bounds, and discharge/export is that direction; a
  facility's rated capacity for eligibility purposes is what it can inject, not what it can draw.

- **`DeliverableKw = DeviceSnapshot.AvailableDischargeKw`.** Same direction, already
  confidence-scaled and nameplate-clamped by decision 0054 - exactly what "how much it could
  actually deliver right now" means.

- **`SecondsToDeliver = 0`, always.** Ingest has no ramp-time telemetry: `DeviceReading` carries
  a power reading, a state of charge and a temperature, nothing describing how long a device
  takes to reach a commanded setpoint. Defaulting to 0 means the delivery-deadline rule never
  binds under today's telemetry - `TooSlowToDeliver` is reachable in `Vpp.Rules.Tests` (which
  constructs snapshots directly) but not yet through this engine. Flagged here rather than
  silently true, so a future ramp-time signal is understood as closing a gap, not changing a
  rule.

- **`ReadingIsFresh = Confidence > 0`.** Decision 0054's decay horizon already is "the
  configured point" PLAN-phase2.md 2.4 asks the staleness tests to pin: confidence reaches
  exactly 0 at the horizon and stays there, so this is the natural boolean reading of a
  continuous quantity, not a second threshold layered on top of it.

- **`Enrolled = DeviceInfo.Enrolled`.** The registry-level consent flag, deliberately *not*
  combined with `EventHistory.IsKnownOptedOut` (decision 0055's reactive, dispatch-discovered
  occupant override). Eligibility asks "does this facility qualify for the program at all";
  dispatch admission asks "should we send this specific command right now." A device can be
  statutorily eligible while a recent occupant override still blocks the next dispatch - folding
  the two together would make "eligible" flicker on events the statute has nothing to do with.
  `EnrollmentValidator` remains the only place `KnownOptedOut` is enforced.

- **Devices the builder cannot answer for are omitted, not defaulted.** `Build` returns `null`
  when `DeviceInfo` or `DeviceSnapshot` is missing - no registry entry, or a device that has
  never sent a reading. `EligibilityEngine.EvaluateAll` iterates `FleetState.AllSnapshots`
  (devices with at least one recorded reading) and skips any that fail to resolve against the
  registry. The same "unrepresentable, not wrong" stance decision 0052 took for fuel cells: a
  device nothing has ever been heard from has no eligibility answer, not a false one.

## Consequences

- `Vpp.Ingest` gains a `Vpp.Eligibility` project reference (permitted - `Vpp.Ingest` may
  reference any `Vpp.*` project, per `Architecture.Tests`) and wires `EligibilityEngine` as a
  singleton alongside the `DeviceRegistry`/`FleetState` it already holds.
- The active profile for the live service is `RulesProfile.SpokaneToday` by default - the
  real-world baseline, not the `RtoBaaja2108` counterfactual - selectable by configuration the
  same way `MQTT_BROKER_HOST` is, for when Phase 5's sweeps need the other one live rather than
  only in `Vpp.Rules.Tests`.
- `DispatchableOnSignal` and `SecondsToDeliver` are the two fields most likely to need revisiting
  as the simulation grows a real control path for more device kinds and a real ramp-time signal.
  Both are written here precisely so that revisiting is a one-line, documented change rather than
  an undocumented one.
