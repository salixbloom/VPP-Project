# 0031. Sim time: a message-following provider, a wall-clock driver

- **Status:** Superseded by [0099](0099-no-simulation-clock.md)
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.5 asks for "`SimTimeProvider : TimeProvider` that follows `ClockState` messages" with
five clock modes, and tests that each mode "advances correctly, driven by `FakeTimeProvider`".
Those two requirements pull in opposite directions: something that merely *follows* broadcast
messages has no use for a wall clock, while "real time" and "x60" are meaningless without one.

Resolving that is the whole design.

## Decision

**Two types, split along that seam.**

| Type | Where | Role |
|---|---|---|
| `SimTimeProvider` | `Sim.Core` | A `TimeProvider` whose now is sim time. Follows commands; never consults a wall clock. |
| `SimClockDriver` | `Sim.Core` | Converts elapsed **wall** time into sim time per mode. Takes an injected `TimeProvider`, so tests drive it with `FakeTimeProvider`. |
| `ClockStateAdapter` | `Sim.Host` | Maps the wire `ClockState` onto the provider. |

The scenario host runs a driver and publishes `ClockState`; every other service only ever follows
those messages. That is what makes one clock authoritative.

**The adapter lives in `Sim.Host`, not `Sim.Core`.** `ClockState` is in `Contracts`, which carries
`Google.Protobuf`. Putting that in the hot path contradicts the spirit of
[0022](0022-vpp-contracts-only.md) and of `Sim.Core` being allocation-sensitive, so `Sim.Core`
defines its own `SimClockMode` enum mirroring the wire one, and `Sim.Host` - which already
references both - does the translation. The architecture rules would have *permitted*
`Sim.Core -> Contracts`; this is a tighter line than they require.

**Monotonic within a run.** A command carrying an earlier sim time than the current one is
**ignored** - not applied, not thrown. This clock follows broadcasts that can arrive late or
duplicated, and a subscriber must neither rewind nor crash because of delivery order. The whole
command is discarded, including its mode and speed, because it describes a moment already passed.
`IgnoredRewindCount` exposes how often this happens, so dropping messages is observable rather
than invisible.

**A new run is the one legitimate rewind.** `ClockState.run_id` increments on scenario restart, so
a higher run id resets sim time and cancels pending timers - anything scheduled against the old
run is meaningless. Monotonicity therefore holds *within* a run id, which is the only place it can
hold. A command from an *older* run is ignored.

**Only two modes derive from wall time.** `RealTime` and `Scaled` consume elapsed wall seconds.
`Paused` does not advance. `SingleStep` and `AsFastAsPossible` advance only via
`SimClockDriver.Step(seconds)`, because for those the engine - not the wall clock - decides how far
a batch got. Elapsed wall time is always *consumed* even in modes that ignore it, so resuming from
a pause does not retroactively apply the paused interval.

## Consequences

- Every mode is testable with no sleeping and no dependence on real elapsed time, which
  `AGENTS.md` bans.
- **Sub-second durations are not representable.** Decision [0004](0004-step-sizes.md) fixes the
  physics step at 1 s, so timer due-times round **up** - "not before the requested time" is the
  safer direction. The driver carries the fractional remainder, so a 0.25x clock still advances
  after four ticks rather than rounding to nothing forever.
- **A periodic timer fires once per catch-up, not once per missed period.** At "as fast as
  possible" the clock can jump an hour; firing a 5-minute timer twelve times would be a callback
  storm. The due time is advanced past now and stays on the original grid.
- Timer callbacks run **outside** the provider's lock, so a callback may safely read the clock.
- The adapter **falls back to real time** when a `Scaled` message carries a non-finite or
  non-positive multiplier, rather than throwing: a publisher sending rubbish must not kill every
  subscriber.
- `SimTimeProvider` is not a general-purpose `TimeProvider`: `GetTimestamp`/`TimestampFrequency`
  come from the base class and are wall-based. Nothing should use those for sim timing.

## Enforcement

`Sim.Core.Tests` (`Unit` + `Property`) and `Sim.Host.Tests` (`Unit`) - 37 tests covering all four
items `PLAN.md` 0.5 names, including the monotonicity property over arbitrary command sequences
with `Gen.Enum<SimClockMode>()` so an unset wire enum is exercised too.

**Proven non-vacuous:** inverting the rewind guard in `SimTimeProvider.Apply` so it ignores forward
moves instead of backward ones failed **18 tests**; the build exited 0 first, so that result was
not a stale assembly.
