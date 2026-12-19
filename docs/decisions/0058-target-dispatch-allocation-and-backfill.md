# 0058. Finishing 2.6: target allocation, backfill, and why two items needed no new code

Status: Accepted
Date: 2026-12-19

## Context

`PLAN-phase2.md` 2.6 was left minimal on purpose (decision 0055): no pool selection, no ramp
coordination or backfill, because 2.5 did not exist yet and `Dispatcher.Dispatch` only ever sent
one caller-supplied setpoint to one caller-named device list. With 2.5 now built (decision 0057),
the remaining checklist items become buildable:

- "Split the target by availability, state of charge, comfort headroom, response time."
- "Backfill shortfalls from reserve devices, release at event end, ramp coordination."

Comfort headroom and response time were already named as unrepresentable in decisions 0055
(`DeviceInfo` carries no comfort-band fields) and 0056 (`SecondsToDeliver` has no telemetry to
measure it from). The other four needed a real answer each.

## Decision

**A new `TargetAllocator.Allocate(candidates, targetKw)`** (`Vpp.Dispatch`) splits an aggregate
discharge target across candidates by effective capacity, greedily largest-first, so the fewest
devices are committed and the rest stay untouched as reserve. Deliberately a pure arithmetic
function over `(DeviceId, CapacityKw)` pairs the caller has already worked out - it does not
reach into the registry or fleet state itself, the same separation `AggregationEligibility`
keeps from its callers.

**`Dispatcher.DispatchTarget(candidateDeviceIds, targetKw, start, duration)`** does the domain
work the allocator stays free of: for each candidate, computes effective capacity as
`min(AvailableDischargeKw, SustainableDischargeKw)`, where the latter is the same reserve-floor
math `EnrollmentValidator` already enforces reactively - `(StateOfChargeFraction -
ReserveFloorFraction) * CapacityKwh / durationHours` - computed here *proactively* so a low-SoC
device is offered only what it can actually sustain for the full request, not handed a share
sized off nameplate alone and denied after the fact. This is "split... by availability, state of
charge" literally, not just nameplate-aware.

**Backfill is the same allocation loop run again on the untried reserve.** Each round: allocate
the still-outstanding amount (`target - committed so far`) across whichever candidates have not
yet been tried; dispatch each share through the ordinary `Dispatch` (so every `EnrollmentValidator`
rule still applies to it); anything denied simply does not join `committed`, so the next round's
outstanding amount already reflects it - the identical path whether a share was denied
(`KnownOptedOut`, an event-count limit, anything reactive) or the allocator merely ran out of
capacity to offer in the first place. Bounded by construction: every round either finds the
reserve empty or tries at least one new candidate, so at most `candidates.Count` rounds ever run.

**`DispatchTargetResult.AchievedKw` is tracked directly as a running sum of committed shares, not
derived as `target - leftover`.** An earlier draft derived it that way and was wrong: it treated
"nothing was denied this round" as "the target was fully met," which collapses the moment a
round's allocator output is smaller than the outstanding target simply because capacity ran out
(nothing denied, but also nothing left to try) - caught by the Property-category sweep (below)
before this ever reached review, not after.

**"Release at event end" needs no new code at all - verified against `Sim.Core`, not assumed.**
`BatteryDispatch.IsDispatched(now)` is `_hasControl && now < _endSeconds`; `ChoosePower` targets
the commanded setpoint only while dispatched, and the device's own `localKw` behavior otherwise,
ramping there with the same `_rampKwPerSecond`. The `duration_seconds` decision 0055 already puts
in every `DispatchCommand` is sufficient on its own; the simulated device releases itself
automatically the instant `now` reaches `start + duration`. There was never a VPP-side gap here,
only an unverified assumption that there might be.

**Ramp coordination is unrepresentable, not merely undone - checked against `Sim.Core`, not
assumed either.** `RampKwPerSecond` lives on `DeviceLinkProfile`, entirely `Sim.Core`-internal;
no `Contracts` message carries it or anything like it. The VPP cannot coordinate ramps across
devices it has no visibility into the ramp rate of. This is the same category of gap as decision
0056's `DispatchableOnSignal`/`SecondsToDeliver` and decision 0057's circuit headroom: stated as a
modelling gap in `PLAN-phase2.md`, not silently left off the checklist as if forgotten.

## Consequences

- `Vpp.Ingest` gains `POST /dispatch/pool/{circuitId}`: the aggregate "deliver X kW from this
  circuit" surface, refusing outright (without trying any device) when the circuit's pool is not
  poolable at all - decision 0057's `CircuitConstrained` exclusion, an ineligible aggregation, or
  no eligible device present. The per-device `POST /dispatch` from decision 0055 is unchanged and
  still the right tool for the scripted driver naming devices directly.
- If `Contracts` ever grows a ramp-rate hint, `Dispatcher.DispatchTarget` is the one place that
  would gain real coordination logic (e.g., staggering starts) rather than the current implicit
  "every device ramps on its own, uncoordinated."
