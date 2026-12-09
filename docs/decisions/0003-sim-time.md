# 0003. Sim time is `long` seconds since a fixed epoch

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

The simulation has to be deterministic and reproducible (`PLAN.md` guiding principle 3), run faster
than real time, pause, single-step, and restore from snapshots. Any dependency on wall-clock time
breaks all of that. `DateTime` additionally invites time-zone and daylight-saving logic into the hot
path, where it has no business being.

## Decision

Sim time is a **`long` count of seconds since a fixed epoch**, carried explicitly in every message
and passed to every function that needs it. Never wall-clock time in simulation logic.

- Services follow `ClockState` messages through `SimTimeProvider : TimeProvider` (`PLAN.md` 0.5).
- Tests use `FakeTimeProvider` or sim time, never `Thread.Sleep`.
- Calendar concerns - local time, daylight saving, day of week for occupant schedules - are resolved
  by converting sim time at the point of use, not by storing local time.

## Consequences

- Identical results at any clock speed, including as-fast-as-possible, and across snapshot/restore.
- `long` seconds covers geological spans, so overflow is a non-issue; integer time also means no
  floating-point drift in the accumulated clock.
- Second resolution matches the 1 s physics step ([0004](0004-step-sizes.md)). Sub-second effects
  are not representable and are out of scope.
- Every signature needing time grows a parameter. That verbosity is the point: a function without a
  time parameter demonstrably cannot depend on time.

## Enforcement

`PLAN.md` 0.5 requires monotonicity property tests over arbitrary clock-command sequences, and the
determinism suite compares state hashes across runs and thread counts. `AGENTS.md` bans
`Thread.Sleep` and wall-clock time in tests.
