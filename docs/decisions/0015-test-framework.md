# 0015. xUnit v3 on Microsoft.Testing.Platform, no VSTest

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` names xUnit. Phase 0.1 started on xUnit v2, then v3 was adopted. v3 is not a package bump:
it is Microsoft.Testing.Platform (MTP) native, and MTP refuses to run under VSTest on .NET 10 SDK
and later - "Testing with VSTest target is no longer supported by Microsoft.Testing.Platform on .NET
10 SDK and later".

## Decision

- **xunit.v3** (4.0.4), with test projects as `OutputType=Exe` as v3 requires.
- **MTP mode** for `dotnet test`, via `global.json`: `"test": { "runner": "Microsoft.Testing.Platform" }`.
- **Removed:** `Microsoft.NET.Test.Sdk` and `xunit.runner.visualstudio` (both VSTest).
- `Tests.Shared` is a helper **library**, so it references `xunit.v3.extensibility.core` instead -
  the v3 target hard-errors on a non-Exe project referencing `xunit.v3`. The split is conditioned on
  `$(MSBuildProjectName)` because `$(IsTestProject)` is set in the csproj, which MSBuild evaluates
  after `Directory.Build.props`.

## Consequences

- **Filter syntax changed**, which matters for CI tiering: MTP uses `--filter-trait` and
  `--filter-not-trait`, not VSTest's `--filter`. Same-type trait filters OR together; negations AND
  together. Both verified.
- **MTP exit code 8 means "zero tests ran"** - see [0024](0024-ci-tiering.md).
- `Xunit.TestResult` in v3 collides with `NetArchTest.Rules.TestResult`, so the architecture tests
  alias it.
- Coverage had to change too, because `coverlet.collector` is a VSTest data collector -
  [0016](0016-coverage-tooling.md).

## Enforcement

The whole suite runs under MTP in CI and locally; 7 tests green. Verified that trait filtering
discriminates in both directions rather than passing vacuously.
