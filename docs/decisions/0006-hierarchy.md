# 0006. device to home to transformer to circuit to substation

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Grid services are sold against a topology, constraints bind at particular levels, and the simulation
has to parallelise. All three need one agreed containment hierarchy, and the parallel decomposition
must line up with it or the engine needs locks.

## Decision

Exactly five levels, each belonging to exactly one parent:

```
device -> home (meter) -> transformer -> circuit -> substation
```

**The circuit is the unit of parallelism** - "circuit" and "sim region" are the same thing. Homes are
sorted by circuit, then transformer, so every region is a **contiguous range** in every state array
and a worker writes only its own range.

The home is the metering boundary: `MeterInterval` is per home, and that is what settlement uses.

## Consequences

- Aggregation is a sum up the levels, exactly reconcilable at each one - the conservation tests in
  `PLAN.md` 1.2 assert this.
- Region-level parallelism needs no locks and avoids false sharing, because ranges are disjoint and
  contiguous.
- Splitting or merging regions must not change any home's trajectory - a required metamorphic test.
- Anything that does not fit the tree - a device shared between homes, meshed circuits, secondary
  networks - is unrepresentable. This is accepted because `PLAN.md` 1.7 already specifies a
  **synthetic** radial topology ("substations -> circuits -> transformers sized to their homes")
  rather than the real Avista network. **UNCONFIRMED:** whether Spokane's actual distribution system
  is purely radial has not been checked. It matters only if the model is ever reconciled against
  real feeder topology; for a synthetic city built to match ACS tract totals, the tree is a
  modelling choice, not a claim about the real grid.
- Grid constraints are published per circuit, so a constraint finer than a circuit cannot be
  expressed.

## Enforcement

`PLAN.md` 1.1 property tests: every home belongs to exactly one transformer, every transformer to one
circuit, every circuit to one substation; region ranges are contiguous, non-overlapping and cover
all homes. Plus the 1.2 conservation and metamorphic tests.
