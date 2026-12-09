# 0028. Four `PLAN.md` 0.2 items are deliberately deferred

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

The 0.2 workflows run green on real runners across the push, integration and nightly tiers. That is
not the same as 0.2 being complete: measured against its five checkboxes it is roughly two. The
remainder depends on code that does not exist yet, so the choice was between leaving placeholder
jobs that fail nightly for unrelated reasons, or recording explicit deferrals.

## Decision

The following `PLAN.md` 0.2 items are **deferred, tracked here**, not quietly dropped:

| Item | Blocked on | Current state |
|---|---|---|
| Coverage **report** and threshold | 0.7 | Raw Cobertura XML uploaded; ReportGenerator not installed; **no threshold enforced** |
| Integration and end-to-end tests actually testing something | 0.6 | Jobs run but the categories hold **zero tests**; they pass via `--ignore-exit-code 8` |
| Benchmark smoke **run** | 1.15 | `benchmark-smoke` only **builds** the project. **No longer blocked:** a real benchmark now exists (`UnitStructBenchmarks`) and BenchmarkDotNet runs on .NET 11 via [0029](0029-benchmarkdotnet-prerelease.md), so this could be closed whenever wanted - it remains deferred by choice, not by obstacle |
| Nightly benchmarks-with-regression and Stryker mutation | 1.15 / 0.7 | Both jobs exist but are `if: false`; **two of nightly's three duties do not exist** |
| Publish **mutation and benchmark** reports as artifacts | 1.15 / 0.7 | Coverage only |
| `buf breaking` actually running | 0.4 | `proto.yml` written, path-filtered, **never triggered** - no `.proto` exists |

## Consequences

- CI is honest about what it checks today rather than green on work that is not happening.
- **A green CI is a weak signal right now**: several jobs pass because they have nothing to do.
  Anyone reading these runs as broad coverage would be misled.
- Each item must be revisited at the phase named above. `0028` should be superseded, not edited, when
  they are closed.

## Enforcement

This record plus the `TODO(PLAN.md N.N)` comments beside each disabled job in
`.github/workflows/*.yml`.
