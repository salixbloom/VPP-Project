# 0057. Pooling: per-circuit grouping, and what "respecting circuit limits" can mean at all

Status: Accepted. Eligibility now lives in this project ([0100](0100-projects-hold-what-runs.md))
Date: 2026-12-19

## Context

`PLAN-phase2.md` 2.5 asks for an engine that groups eligible devices into pools of at least
100 kW, "respecting circuit limits and `GridConstraint`", rebalancing on join/drop/stale while
keeping pools stable when possible, and flagging pools at risk of falling below the minimum.

`Vpp.Rules`'s `AggregationEligibility` (2.0, decision 0052) already decides whether a *given* set
of facilities is an eligible aggregation - two or more eligible members, 100 kW combined,
counting only eligible members. What 2.5 adds is deciding *which* devices go into *which*
candidate set in the first place, continuously, and the circuit-limit part of that turned out to
be a representability question before it was a design question: `Contracts` carries no circuit
rating and no continuous loading figure at all. `GridConstraint` (`grid.proto`) publishes a
`loading_fraction` - a ratio, not a kW figure - and only on a transition into or out of a
constrained state, never while the state persists. The absolute rating (`GridRatings`, kW) lives
only in `Sim.Grid`, which the VPP side may never reference. "No pool's capacity exceeds its
circuit's headroom" cannot be checked in kW terms with the information this VPP is allowed to
have - the same category of gap decision 0052 named for fuel cells and decision 0056 named for
dispatch capability and ramp time.

## Decision

**Pools are scoped to one circuit each**, never spanning circuits. Two reasons, not one: it is
the only grouping that makes "respecting circuit limits" checkable at all from what `Contracts`
publishes, and it matches how dispatch already addresses the fleet - `vpp/dispatch/{circuit}`
(decision 0055) has no way to command a cross-circuit group as a single thing regardless.

**"Respecting... `GridConstraint`" is binary, not a kW comparison**: a circuit currently known
to be `Constrained` (the latest transition a new `CircuitConstraintTracker` has recorded - the
same "remember the last message" shape `ClockTracker` already uses) makes its pool not poolable,
full stop, regardless of what `AggregationEligibility` says about it. This is the entire extent
of what a `loading_fraction` delivered only on transitions can support; a partial-headroom
calculation would be fabricating a precision the input does not have. `CircuitConstraintTracker`
lives in the new `Vpp.Pooling` project, not `Vpp.Fleet`, since nothing else needs it.

**The engine is a pure function, recomputed from scratch on every call** - same shape as
`FleetState` (decision 0054) and `EligibilityEngine` (decision 0056): `BuildPools(now, profile)`
reads the registry, the fleet state, and the constraint tracker, and returns the pools as they
stand right now. This resolves "rebalance on join/drop/stale" and "keep pools stable when
possible" together without separate machinery for either: a device going stale drops out through
`FacilityEligibility`'s own staleness check exactly as it already does for 2.4, which removes it
from its circuit's pool on the very next call: that *is* the rebalance. Nothing is stable by
inertia; it is stable because the same inputs deterministically produce the same output, so nothing
moves unless the eligible set actually changed.

**A pool's members are only its circuit's currently-eligible devices** - an ineligible device on
the same circuit is never counted, matching `AggregationEligibility`'s own "only eligible members
count" rule rather than adding a second standard next to it.

**"At risk of falling below 100 kW" is defined concretely**: a pool is at risk when it is
currently eligible but would drop below the minimum aggregation capacity if its single largest
contributor left. This ties "at risk" to an actual, specific scenario (one device's departure)
rather than an arbitrary proximity margin, and is cheap to compute (one `Max` over members
already being summed).

**No bin-packing.** The plan does not ask pools to be sized or balanced against each other -
only grouped, thresholded, and flagged - so every eligible device on a circuit joins that
circuit's one pool. There is exactly one pool per circuit with at least one eligible device; a
circuit with none has nothing to report, the same stance decision 0056 takes for a device
nothing has ever been heard from.

New project `Vpp.Pooling`: `Contracts`, `Vpp.Fleet`, `Vpp.Rules`, `Vpp.Eligibility` only (reuses
`FacilitySnapshotBuilder` and `FacilityEligibility`/`AggregationEligibility` rather than
re-deriving eligibility independently) - no infrastructure, no `Vpp.Ingest`, no `Vpp.Dispatch`
(pooling reports candidates; it does not place commands). Same pure-function bar as every
project before it in this phase.

## Consequences

- `PLAN-phase2.md` 2.5's literal "no pool's capacity exceeds its circuit's headroom" test is
  satisfied by construction rather than by a kW comparison: there is no kW headroom figure to
  compare against, so the binary `CircuitConstrained` exclusion is the whole of what "respecting
  circuit limits" can mean here. Stated in the plan update and in `Pool`'s own doc comments, not
  left implicit.
- If `Contracts` ever grows an absolute circuit rating (or a continuously-published loading
  figure rather than transition-only), this is the one place that would need to change to use
  it - `CircuitConstrained` would become a graded headroom instead of a binary exclusion.
- `Vpp.Eligibility` and `Vpp.Pooling` were both missing their own `Architecture.Tests`
  dependency-bar rules until now (`Vpp.Eligibility`'s was never added when 2.4 landed); both are
  added together here.
