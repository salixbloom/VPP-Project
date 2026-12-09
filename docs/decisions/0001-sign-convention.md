# 0001. Positive kW means drawing from the grid

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Every quantity here can flow both ways: a battery charges and discharges, a home with PV imports at
night and exports at noon, a transformer carries power in either direction. A codebase that is not
ruthless about one sign convention accumulates `Math.Abs` calls and sign flips at its boundaries,
and the resulting bugs are silent, because the magnitudes still look plausible.

## Decision

**Positive kW = drawing from the grid. Negative kW = exporting to the grid.**

No exceptions: device power, home net load, transformer, circuit and substation totals, dispatch
setpoints, and every message field.

It follows that a home's net load is the signed sum of its components. PV is negative while
producing. A battery is positive while charging, negative while discharging.

## Consequences

- The sign alone gives the direction of flow. No field needs a separate direction flag.
- Aggregation is plain addition at every level of the hierarchy (see
  [0006](0006-hierarchy.md)), with no per-device sign handling.
- Anything inherently one-directional - grid import for billing, export for compensation - needs an
  explicit conversion rather than reading the raw value. `Units.ToGridImportKw` and
  `Units.ToGridExportKw` do that and clamp at zero.
- The cost: "load" and "generation" are not separate concepts in the model. Code wanting only one of
  them has to say so.

## Enforcement

`Sim.Core.Units` provides the sign-aware helpers, covered by `Sim.Core.Tests/UnitsTests.cs`
(`Category=Unit`). The real guard is the conservation property test required by `PLAN.md` 1.2 - each
home's net load equals the signed sum of its components - which is owed when the reference engine
lands.
