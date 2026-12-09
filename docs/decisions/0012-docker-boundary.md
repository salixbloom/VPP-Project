# 0012. Core test categories must never require Docker

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Observed directly while setting up Phase 0: host `dotnet` 11.0.100 worked while Docker Desktop's
Linux engine was not running (`open //./pipe/dockerDesktopLinuxEngine: The system cannot find the
file specified`). If the core model suites had depended on a container runtime, no modelling work
would have been possible in that state.

## Decision

The `Unit`, `Property`, `Analytical`, `Golden`, `Determinism`, `Equivalence`, `Metamorphic`,
`Statistical`, `Contract` and `Architecture` categories **must never require Docker**.

Only `Integration` and `EndToEnd` may. If a core-category test starts needing a container, that is a
design smell in the test - fix the test, do not relax the rule.

## Consequences

- The model suites run whenever the SDK runs, regardless of container runtime state.
- It matches the CI tiering ([0024](0024-ci-tiering.md)): the push tier never touches Docker.
- It pushes design toward testable seams - a fake broker rather than a real one for unit-level
  behaviour - which is desirable anyway.
- The cost: some behaviour can only be covered at the `Integration` level, so those suites carry
  more weight and must be genuinely exercised rather than left empty. They are currently empty, and
  that is tracked in [0028](0028-phase-0-2-deferrals.md).

## Enforcement

The CI push tier excludes only `Integration`, `EndToEnd`, `Validation` and `Performance`, so a core
test that needs Docker fails there. Nothing automatic prevents a developer introducing such a
dependency locally; review covers that.
