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

Review, plus the `Units` helpers, which only speak kW/kWh/seconds. No analyzer enforces this. A
unit-of-measure type system was considered and rejected as too heavy for a struct-of-arrays hot path
that must not allocate.
