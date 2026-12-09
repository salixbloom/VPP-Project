# 0002. kW, kWh and degrees Celsius only

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Energy modelling mixes W, kW, MW, Wh, kWh, MWh, Btu, therms, Fahrenheit and Celsius, often within
one dataset. NREL ResStock, NOAA weather and EIA-930 do not agree with each other. Unit confusion is
the classic source of silent order-of-magnitude errors, and a simulation whose output is compared
against real load shapes (`PLAN.md` 1.13) cannot afford them.

## Decision

Inside the system the only units are:

| Quantity | Unit |
|---|---|
| Power | **kW** |
| Energy | **kWh** |
| Temperature | **degrees Celsius** |
| Time | **seconds** (see [0003](0003-sim-time.md)) |

No other unit appears in a field, variable, parameter or message. Conversion happens **once**, at
the ingest boundary, inside the parser that reads the external source.

Names need not repeat the unit where the type makes it unambiguous, but anything that could be
misread carries a suffix: `powerKw`, `energyKwh`, `tempC`.

## Consequences

- Arithmetic across subsystems needs no conversion, so there is nowhere for one to be forgotten.
- kW rather than W keeps residential values in a human range (roughly 0.1-20), which keeps traces
  readable and `float` precision comfortable ([0007](0007-number-types.md)).
- Ingest code carries all the conversion complexity and must be tested against real files with their
  real units - `PLAN.md` 1.7 requires that.
- Human-facing reports may present MW or therms, but only at the presentation layer.

## Enforcement

Review, plus the `Units` helpers, which only speak kW/kWh/seconds. **No analyzer enforces this**,
which is the weak point of this record: a `double` holding watts is indistinguishable from one
holding kilowatts.

A unit-of-measure type system (wrapper structs, or a library such as UnitsNet) would enforce it at
compile time.

### Evaluation (measured 2026-12-09)

This has now been **measured**, not assumed - `benchmarks/Sim.Benchmarks/UnitStructBenchmarks.cs`,
with a `readonly record struct PowerKw(float Value)` carrying `+`, `-`, `*`, over 100,000-home
arrays running `net = base + hvac - pv`:

| Kernel | InProcess ratio | ShortRun ratio | Allocated |
|---|---|---|---|
| scalar `float` (baseline) | 1.000 | 1.000 | **0** |
| scalar `PowerKw` | 1.135 | **0.983** | **0** |
| SIMD `float` | 0.613 | 0.589 | **0** |
| SIMD `PowerKw` via `MemoryMarshal.Cast` | **0.584** | **0.526** | **0** |

Findings:

1. **No memory cost.** `Unsafe.SizeOf<PowerKw>()` is 4 bytes, identical to `float`, so the
   struct-of-arrays layout is unchanged.
2. **No allocation.** `MemoryDiagnoser` reports zero allocated bytes for every variant, so the
   zero-allocation gate in `PLAN.md` 1.2 is not threatened.
3. **No vectorisation barrier.** `MemoryMarshal.Cast<PowerKw, float>` reinterprets the array in
   place, so the same SIMD kernel applies and runs at least as fast as the raw-float version.
   Results were verified byte-identical to the float path.
4. **The scalar penalty is NOT reproducible.** The two jobs disagree - 1.135x versus 0.983x - with
   error bars of +/-11,235 ns on a 70,208 ns baseline. An earlier stopwatch harness suggested a firm
   14% penalty and would have led to the wrong conclusion; that harness was deleted. This is the
   concrete reason `PLAN.md` mandates BenchmarkDotNet over ad-hoc timing.

**So performance is not the obstacle.** The real costs are ergonomic:

- Each unit type needs operators **plus** `Add`/`Subtract`/`Multiply` named alternates, because
  CA2225 is an error under `latest-all` ([0014](0014-analyzer-level.md)).
- More importantly, **the type protects the API boundary, not the hot loop.** A vectorised kernel
  casts to `Span<float>` and does its arithmetic untyped, so unit safety disappears exactly where
  the arithmetic happens. The benefit lands on signatures, message mapping and ingest conversion -
  which is, to be fair, where unit mistakes actually get made.

**Recommendation:** adopt unit types at public API and message boundaries if adopted at all, and
keep raw `float`/`double` arrays inside kernels. **Not yet decided** whether to adopt - the
measurement removes the performance objection but not the boilerplate cost.
