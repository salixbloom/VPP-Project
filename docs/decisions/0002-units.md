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

Both options named above were measured - a hand-rolled wrapper **and** the library alternative.
`benchmarks/Sim.Benchmarks/UnitStructBenchmarks.cs`, 100,000-home arrays running
`net = base + hvac - pv`, BenchmarkDotNet with 5 warmup / 15 iterations on two jobs
(out-of-process `ShortRun` and `InProcess`):

| Kernel | Mean (InProcess) | Ratio | ShortRun ratio | Allocated |
|---|---|---|---|---|
| scalar `float` (baseline) | 49,383 ns | 1.000 | 1.000 | **0** |
| scalar `PowerKw` wrapper | 44,592 ns | **0.903** | **0.924** | **0** |
| scalar **`UnitsNet.Power`** | **3,868,737 ns** | **78.4x** | **76.1x** | **0** |
| SIMD `float` | 25,857 ns | 0.524 | 0.537 | **0** |
| SIMD `PowerKw` via `MemoryMarshal.Cast` | 26,033 ns | 0.527 | 0.590 | **0** |

Struct sizes, reported rather than timed:

| Type | Size |
|---|---|
| `float` | 4 bytes |
| `PowerKw` wrapper | **4 bytes** |
| `UnitsNet.Power` | **24 bytes** |

Findings:

1. **A single-field wrapper costs nothing.** 4 bytes, identical to `float`, so the
   struct-of-arrays layout is unchanged. In the scalar kernel it measured *slightly faster* than
   raw float (0.903x / 0.924x, consistent across both jobs with tight error bars) - treat that as
   "no measurable penalty" rather than a real speedup.
2. **Zero allocation everywhere**, per `MemoryDiagnoser`. The gate in `PLAN.md` 1.2 is not
   threatened by either option.
3. **No vectorisation barrier.** `MemoryMarshal.Cast<PowerKw, float>` reinterprets the array in
   place, so the same SIMD kernel applies and runs at parity with raw float. Results were verified
   byte-identical.
4. **UnitsNet is disqualified, on two independent grounds.** It is **76-78x slower** in the scalar
   kernel - consistent across both jobs, tight error bars, not noise - and `UnitsNet.Power` is
   **24 bytes**, six times `float`. At 1,000,000 homes across several arrays that multiplies the
   hot state alone, before the throughput cost. It is a fine library for boundary and
   presentation code; it cannot be in a step kernel.

**Two earlier conclusions in this record were wrong and are superseded**, both from insufficient
measurement:

- An ad-hoc stopwatch harness measured the wrapper at 1.142x and looked like a firm 14% penalty.
- A first BenchmarkDotNet run using `ShortRunJob` - only **3** iterations - gave 1.135x and 0.983x
  on the two jobs, from which this record concluded "the penalty is within noise". That was itself
  built on unreliable data; at 15 iterations the result is a consistent 0.90-0.92x.

The lesson is not "BenchmarkDotNet good, stopwatch bad" - it is that iteration count and error bars
decide whether a number means anything. `PLAN.md` 1.15's suites should not use `ShortRunJob` for
anything a decision rests on.

**So performance is not the obstacle for a hand-rolled wrapper.** The remaining costs are
ergonomic:

- Each unit type needs operators **plus** `Add`/`Subtract`/`Multiply` named alternates, because
  CA2225 is an error under `latest-all` ([0014](0014-analyzer-level.md)).
- More significantly, **the type protects the API boundary, not the hot loop.** A vectorised kernel
  casts to `Span<float>` and does its arithmetic untyped, so unit safety disappears exactly where
  the arithmetic happens. The benefit lands on signatures, message mapping and ingest conversion -
  which is, to be fair, where unit mistakes actually get made.

**Recommendation:** if unit types are adopted, use **hand-rolled single-field wrappers**, never
UnitsNet, and apply them at public API and message boundaries while keeping raw `float`/`double`
arrays inside kernels. **Not yet decided** whether to adopt at all - the measurement removes the
performance objection but not the boilerplate cost.
