# 0007. `float` for state, `double` for accumulators

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

State arrays dominate memory at 1,000,000 homes and the step kernel is memory-bandwidth bound, so
32-bit state halves traffic against 64-bit. But `float` carries only about 7 significant decimal
digits: an accumulator taking a small increment every second across a simulated year loses precision
visibly, and energy ledgers feed settlement.

## Decision

- **`float`** for instantaneous state: power, temperature, state of charge, irradiance.
- **`double`** for anything accumulated over time: energy totals, overload-minutes, ledgers,
  settlement quantities, and interval energies in `MeterInterval`.

## Consequences

- Roughly half the memory and bandwidth for the hot arrays, which is the point.
- Accumulators stay accurate over long runs. A `float` kWh counter incremented 31.5 million times
  per simulated year would drift badly; a `double` will not.
- Mixed arithmetic needs care: promote to `double` before accumulating, and never round-trip an
  accumulator through `float`.
- Determinism is unaffected - both are IEEE-754 and deterministic for a fixed operation order. The
  engine's fixed step order (`PLAN.md` 1.2) is what guarantees reproducibility, not the width.
- Test tolerances must be set per type; `float` state cannot be compared at `double` precision.

## Enforcement

Conservation property tests must hold over long runs, which is exactly where a `float` accumulator
would fail. BenchmarkDotNet with `MemoryDiagnoser` guards the zero-allocation requirement that
motivates the layout in the first place.
