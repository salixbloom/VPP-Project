# 0054. Fleet state: confidence decay, registry lookup, restart rebuild (PLAN-phase2.md 2.2)

- **Status:** Accepted
- **Date:** 2026-12-19

## Context

2.2 needs per-device freshness/confidence that fades as readings age, "never exceeds device
ratings," and rebuilds from TimescaleDB on restart. It also needs device ratings
(`max_charge_kw`/`max_discharge_kw`) to clamp availability, which only the registry
(`sim/registry`, `Contracts.V1.Registry`) carries - so this step includes the minimal registry
lookup 2.3 ("device registry and enrollment") will later extend with enrollment-term enforcement.
Only the lookup is built here; enrollment terms (comfort bands, EV deadlines, opt-out) stay 2.3's.

## Confidence is computed lazily against sim time, not ticked

Decision 0003: never wall-clock time in sim logic. `FleetState` stores, per device, only its last
reading and the device's own clock domain (the `sim_time_seconds` the reading carried) - no
background timer. A caller asks "what does this device look like at sim time T" (`Snapshot(id, t)`
or `AllSnapshots(t)`), and confidence is `max(0, 1 - (t - lastSeenAt) / decayHorizon[kind])`,
computed on demand. This makes the whole class a pure function of (recorded readings, query time):
Docker-free, no background service, no flaky timing in tests - and correct under the simulation's
actual clock (`sim/clock`'s `ClockState.sim_time_seconds`), which can run faster or slower than
wall time.

A device regains full confidence (1.0) the instant a fresh reading arrives, whatever confidence it
had decayed to - "never stays frozen at a stale value" cuts both ways.

## Per-device-kind decay horizons: a directional default, not a measured one

No vendor telemetry to calibrate against (same caveat decision 0048 already carries for its own
thresholds). Picked so a battery/EV/solar inverter - electromechanical state that does not change
instant to instant - decays slower than a heat pump/water heater, whose setpoint-driven behavior
can change within a heartbeat interval:

| Kind | Horizon |
|---|---|
| Battery | 300 s |
| EV charger | 180 s |
| Solar PV | 180 s |
| Base load | 180 s |
| Heat pump | 120 s |
| Water heater | 120 s |
| (unspecified / unknown kind) | 120 s |

All comfortably above decision 0048's 60 s normal heartbeat (15 s under dispatch), so a device
reporting on schedule never erodes toward zero between heartbeats. TODO if a study later needs
these calibrated against something real.

## Availability is confidence-weighted nameplate, not reading-derived

"Availability estimates never exceed device ratings, whatever readings arrive" is satisfied by
definition, not by clamping a reading: `AvailableDischargeKw = Confidence * DeviceInfo.MaxDischargeKw`
(same for charge), never read from the (possibly malformed, possibly glitched) telemetry value
itself. This is deliberately not state-of-charge-aware or comfort-aware yet - that is eligibility's
job (2.4) and the dispatcher's (2.6), both of which read the registry's own fields directly. 2.2
only answers "how much of this device can the VPP currently count on," not "how much can it safely
give up right now."

## Rebuild from TimescaleDB: latest row per device, nothing fancier

`SELECT DISTINCT ON (device_id) ... ORDER BY device_id, sim_time_seconds DESC` seeds `FleetState`
with exactly the last reading 2.1 persisted for each device. A device with no row yet reported
simply has no entry (and therefore no snapshot) until its first message - "unknown" rather than a
fabricated zero.
