# 0019. Legacy `.sln`, projects added flat

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.1 specifies `SpokaneVpp.sln`. On SDK 11.0.100 `dotnet new sln` now defaults to the new
XML **`.slnx`** format, and the first scaffold silently produced `SpokaneVpp.slnx`. The owner asked
for `PLAN.md` to be followed literally.

## Decision

The solution is **`SpokaneVpp.sln`**, created with `-f sln`, and projects are added with
**`--in-root`**.

## Consequences

`--in-root` is not cosmetic preference - the alternatives are broken on this SDK:

| How projects were added | Persisted |
|---|---|
| default (directory-nested) | **7 of 22**, with a bogus "solution folder already contains..." error |
| `--solution-folder src\|tests\|benchmarks` | **10 of 22**, silently |
| `--in-root` | **22 of 22** |

Both failing modes printed "added to the solution" for projects that did not land.

- The cost: no IDE folder grouping - all 22 projects sit flat.
- `.slnx` handled nesting correctly with all 22, so switching to it is the fix if grouping is ever
  wanted; that would mean departing from `PLAN.md`'s literal filename.

## Enforcement

A `--no-incremental` build must produce **22 distinct assemblies**. Checking only the exit code is
insufficient: `dotnet build` reported `exit 0 / 0 Errors` against solutions containing 0 and then 10
projects.
