# 0055. Minimal dispatcher to unblock 2.3's opt-out handling

- **Status:** Accepted
- **Date:** 2026-12-19

## Context

PLAN-phase2.md 2.3 asks for enrollment-term enforcement and "opt-out and override handling: the
VPP stops using a device immediately." Reading `dispatch.proto` before building either: occupant
override is **not** a signal the sim pushes proactively. It only exists as a rejection reason on a
`DispatchAck` (`DISPATCH_RESULT_REJECTED_OCCUPANT_OVERRIDE`), which means it is only discoverable
by actually dispatching a device and seeing whether it comes back rejected - there is nothing to
react to until something sends `DispatchCommand`s and receives `DispatchAck`s. That is 2.6's job in
the original plan order. The owner chose to skip ahead and build a minimal dispatcher now rather
than leave 2.3 half-built or wait.

This is deliberately **not** full 2.6: no pools (2.5 doesn't exist yet), no RulesProfile-driven
eligibility (`Vpp.Rules` is on the unmerged `feature/phase-2-rules`, not available here), no ramp
coordination or backfill-from-reserve-devices. It is exactly enough to make 2.3's two halves real:
a validator that prevents the *foreseeable* enrollment-term violations before a command is ever
sent, and an ack-driven tracker that learns the *unforeseeable* ones (occupant override, offline)
after the fact and excludes that device from future commands.

## What 2.3 can and cannot enforce from real fields

`DeviceInfo` (registry.proto) carries `reserve_floor_fraction`, `enrolled`, `max_events_per_day`,
`max_event_duration_seconds`. It carries **no comfort-band temperature range and no EV departure
deadline** - PLAN.md 2.3's prose mentions both, but neither exists in the wire contract, so neither
is enforceable here. Stated rather than hidden, same as 2.0's fuel-cell/generator gap: this is a
modelling absence, not a bug. If Phase 1 devices gain those fields later, this validator gains
those checks; until then, a comfort-band or EV-deadline violation is unrepresentable, not
permitted.

## EnrollmentValidator: proactive, pure, Contracts-only

Given a `DeviceInfo`, a proposed command (setpoint, duration), the device's current state (from
`FleetState`) and its event history (from `EventHistory`), `EnrollmentValidator` returns
allowed-or-denied-with-reason before anything is published:

- **Not enrolled** → denied.
- **Known opted-out** (an ack already came back `REJECTED_OCCUPANT_OVERRIDE`) → denied, until a
  fresh reading shows the device reporting again - decision 0054's `FleetState` already answers
  "is this device live," so opt-out is cleared implicitly by the same confidence mechanism rather
  than a second expiry timer.
- **Nameplate**: `|setpoint_kw|` must not exceed `MaxChargeKw`/`MaxDischargeKw` depending on sign
  (decision 0001).
- **Reserve floor**: only checked for discharge (positive sign draws from the grid, so an export
  request is negative per decision 0001); projects `SoC - |setpoint_kw| * duration_hours /
  capacity_kwh` and denies if that would fall below `reserve_floor_fraction`. Charging is never
  denied on this ground - there is no analogous "maximum SoC" field.
- **Max event duration**: `duration_seconds > max_event_duration_seconds` denied, unless the field
  is 0 (unlimited, per its own doc comment).
- **Max events per day**: counts events `EventHistory` has recorded for that device in the same
  day (`sim_time_seconds / 86400`) as the proposed one; denied at the limit, unless 0 (unlimited).

## EventHistory: what the VPP itself issued, plus what came back opted-out

Counts **issued** commands, not acknowledged ones - the limit is on what the VPP asks for, which
is what the validator controls directly; whether the device actually delivered is a separate
question for 2.6 proper. Opt-out is recorded only on `REJECTED_OCCUPANT_OVERRIDE`;
`REJECTED_OFFLINE` is left alone deliberately - a comms outage is a different lifecycle (the device
may come straight back), not an owner decision, and conflating the two would make "stops using a
device immediately" over-eager on a transient failure the device may clear after the current
command's own deadline.

## Dispatcher: the thinnest possible "deliver X kW" surface

Given a target device list, a setpoint and a duration at the current sim time, filters through
`EnrollmentValidator`, assigns unique command IDs, and returns the `DispatchCommand`s to publish -
devices that fail validation are simply omitted, with their reason available for the caller to log
rather than the whole request failing. No pool selection logic (2.5): the caller names the devices.
`Vpp.Ingest` exposes this as `POST /dispatch` (device IDs + setpoint + duration in, issued command
IDs + per-device denial reasons out) as the "scripted test driver" PLAN-phase2.md 2.6 asks for in
this phase, pending a real market or UI driver later.
