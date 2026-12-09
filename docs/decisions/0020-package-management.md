# 0020. Central package management with committed lock files

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.1 requires central package management. With 22 projects, per-project versions drift and
produce the diamond-dependency problems that are tedious to diagnose. Reproducibility also demands
that a restore resolve the same graph next month as today.

## Decision

- `ManagePackageVersionsCentrally` with all versions in `Directory.Packages.props`.
- `CentralPackageTransitivePinningEnabled`.
- `RestorePackagesWithLockFile`, with the 22 `packages.lock.json` files **committed**.
- CI restores with **`--locked-mode`**, so a stale lock file fails rather than silently resolving
  something new.
- **Versions are never hand-written.** They are added by `dotnet add package`, which resolves from
  the feed, per `AGENTS.md`'s rule against answering dependency questions from memory.
- Shared test packages are declared once in `tests/Directory.Build.props` rather than per project.

## Consequences

- One place to see and change every version; transitive versions pinned too.
- Reproducible restores, verified: Windows-generated lock files restore successfully on Linux CI
  under `--locked-mode`.
- Adding a package touches two files, and the `xunit` template's hard-coded versions collide with
  central management (NU1008), which is why test projects were created as `classlib`.
- Lock files add churn to diffs on every dependency change. Accepted.

## Enforcement

`dotnet restore --locked-mode` in CI, verified green.
