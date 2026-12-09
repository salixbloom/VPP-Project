# 0016. Coverage via `coverlet.console` as a pinned local tool

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` names "coverlet + ReportGenerator". Moving to MTP ([0015](0015-test-framework.md)) broke
`coverlet.collector`, which is a VSTest *data collector*. An earlier claim that "coverlet cannot work
under MTP" was wrong and overreached: only the collector is incompatible. `coverlet.msbuild` and
`coverlet.console` both exist, and since v3 test projects are plain executables, `coverlet.console`
can wrap them - verified end to end.

## Decision

Coverage is collected with **`coverlet.console`**, installed as a **local** tool in
`dotnet-tools.json` (pinned, in-repo, not a global host install). `Microsoft.Testing.Extensions.CodeCoverage`
was removed as redundant once coverlet was proven working.

## Consequences

Three gotchas, all measured, all encoded in the CI step:

- coverlet needs an **absolute** path to the target; a relative path fails with "The system cannot
  find the file specified".
- `--targetargs` must be **empty**. The native xunit.v3 executable is not the `dotnet test` CLI: it
  rejects `--ignore-exit-code` with "unknown option", exits 3, and coverlet then silently reports
  **0% coverage**.
- coverlet **does not propagate the target's exit code** - it returns 0 even when tests fail or none
  run. So the coverage step *measures*; it never *gates*. The dedicated test step is the gate.
- The apphost is `Name` on Linux and `Name.exe` on Windows, so the CI loop tries both.

**ReportGenerator is not installed**, so coverage is published as raw Cobertura XML with **no
threshold enforced**. `PLAN.md`'s coverage gate is therefore not yet in force - tracked in
[0028](0028-phase-0-2-deferrals.md).

## Enforcement

CI collects coverage for all 9 test projects and uploads the Cobertura files; verified green. No
threshold is checked, by omission rather than design.
