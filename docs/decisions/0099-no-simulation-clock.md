# 0099. Remove the simulation clock nothing runs on (supersedes 0031)

- **Status:** Accepted
- **Date:** 2026-12-27
- **Supersedes:** [0031](0031-sim-time-provider.md)

## Context

Phase 0.5 built `SimTimeProvider`, `SimClockDriver`, `SimTimer` and `ClockStateAdapter` before any
engine or service existed. The services were then built another way. `Sim.Host` steps the engine and
paces it itself, `Vpp.Ingest` keeps a plain clock reading from `ClockState`, and every message carries
its own sim time. Only the clock's own tests used the four types, about 630 lines.

## Decision

Delete all four, with their tests. The rules they stood for stay: sim time is `long` seconds, it is
carried in every message, and sim logic never reads a wall clock. `ClockState` and its modes stay on
the wire.

## Consequences

- No service can hand a sim-time `TimeProvider` to a library that takes one. Nothing planned needs to:
  the scale runs, the one-year runs and the studies all step the engine directly.
- If a service ever needs timers that follow sim time, 0031 has the design and git has the code.

## Enforcement

Review only.
