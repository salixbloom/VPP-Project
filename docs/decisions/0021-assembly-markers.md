# 0021. An `AssemblyMarker` type per source project

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

The architecture tests required by `PLAN.md` 0.1 need a handle on each assembly. More importantly,
**NetArchTest reports a rule over zero types as a pass** - so near-empty assemblies would make every
dependency rule silently vacuous, which is worse than having no rules at all.

## Decision

Each of the ten source projects carries a `public static class AssemblyMarker` in a namespace
matching the project. `Architecture.Tests` resolves each assembly via `typeof(...AssemblyMarker).Assembly`.

## Consequences

- Removing a marker is a **compile error** (`CS0400`, verified) rather than a silent weakening of the
  rules. The compiler, not a test, is the real guard here.
- `Every_inspected_assembly_contains_types` exists as a belt-and-braces check, but **cannot fire for
  a deleted marker** for that same reason. It only becomes a live guard if the rules are refactored
  to resolve assemblies by name (`Assembly.Load("Sim.Core")`).
- The markers are public in executable projects, which trips CA1515 - suppressed by filename scope
  ([0014](0014-analyzer-level.md)).
- Ten files of pure scaffolding. Accepted, and they disappear naturally as real public types arrive.

## Enforcement

Build (CS0400 on removal), plus the vacuity guard test.
