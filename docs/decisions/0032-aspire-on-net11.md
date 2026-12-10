# 0032. Aspire 17 runs on the .NET 11 SDK; no side-by-side install needed

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

[0013](0013-target-framework-and-sdk-pin.md) carried an open risk that threatened all of
`PLAN.md` 0.6: Aspire's documentation stated *"The .NET 10.0 SDK is required for C# AppHosts"*,
while this machine has only **9.0.302** and **11.0.100**. Whether 11 satisfies a requirement
written as "10.0" was unconfirmed, and the fallback was a side-by-side SDK install on the
developer's machine.

That doc line was read when Aspire was at **v13**. Aspire is now at **17.0.1**, so the statement
was stale rather than wrong-at-the-time.

## Decision

**No SDK install.** Aspire 17.0.1 works on SDK 11.0.100, measured rather than inferred:

| Check | Result |
|---|---|
| `dotnet add package Aspire.Hosting.AppHost` | resolves 17.0.1 |
| `src/AppHost` with `IsAspireHost=true` + `DistributedApplication.CreateBuilder` | **builds, 0 warnings 0 errors** |
| `dotnet run --project src/AppHost` | reaches *"Created settings file"* and *"Trusting certificates…"* |

The runtime probe is the part that matters: it got past startup into Aspire's own initialisation,
so the SDK is accepted at run time and not merely at compile time. It was not run to completion -
that needs a container runtime, and Docker's Linux engine was down on this machine at the time
([0012](0012-docker-boundary.md)) - so **"Aspire orchestrates containers successfully" remained
unproven** when this record was written. Only the SDK question was settled here.

**Now proven**, in [0035](0035-aspire-17-orchestration.md): with Docker running, the AppHost brings
up Mosquitto, TimescaleDB and all four services healthy, and the end-to-end tests pass against
them. That record also documents the Aspire 17 API changes this one did not reach.

## Consequences

- `PLAN.md` 0.6 can proceed on the pinned SDK, with no change to
  [0013](0013-target-framework-and-sdk-pin.md)'s `global.json`.
- The probe was **reverted**: `src/AppHost` is a console stub again and the `Aspire.Hosting.AppHost`
  pin was removed, so nothing half-converted is left in the tree. 0.6 starts from clean.
- ~~**Aspire writes `aspire.config.json` next to the AppHost project on first run.** 0.6 must decide
  whether that file is committed or ignored.~~ **RESOLVED** in
  [0035](0035-aspire-17-orchestration.md): gitignored, because it holds machine-local settings.
- Running the AppHost will need Docker's Linux engine started. That is a user action, not something
  this project can arrange.

## Enforcement

None automatic. If a future Aspire release genuinely requires an SDK this machine lacks, the
AppHost build fails loudly, which is the signal to revisit.
