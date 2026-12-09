# 0014. `AnalysisLevel` is `latest-all`

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.1 asks for analyzers "at a strict level". The first attempt used `latest-recommended`,
justified by a guess that `latest-all` plus `TreatWarningsAsErrors` would be unusable noise on an
empty repo. Measurement refuted the guess: `latest-all` raised exactly **one** diagnostic, CA1515,
on the five executable projects' `AssemblyMarker` types.

## Decision

`AnalysisLevel` is **`latest-all`** with `TreatWarningsAsErrors` and `EnforceCodeStyleInBuild`.

CA1515 ("types in an application assembly can be internal") is suppressed by filename scope for
`src/**/AssemblyMarker.cs` only, because those types exist precisely to be referenced from outside
their assembly ([0021](0021-assembly-markers.md)). The rule still applies to every real application
type.

## Consequences

- The strictest documented analyzer set, as `PLAN.md` asks, with warnings failing the build.
- New analyzers arriving in a future SDK may introduce new errors on upgrade. That is the intended
  trade: the SDK is pinned ([0013](0013-target-framework-and-sdk-pin.md)), so upgrades are
  deliberate and their analyzer fallout is dealt with then.
- Suppressions must be narrow and carry a reason. One exists today.

## Enforcement

The build itself: 22 assemblies, 0 warnings, 0 errors, with warnings as errors. CI runs the same
build.
