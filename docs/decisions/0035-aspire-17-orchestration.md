# 0035. Aspire 17 orchestration: path-based projects, declared endpoints, no data volume

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.6 asks for an AppHost running Mosquitto and TimescaleDB containers plus four services.
[0032](0032-aspire-on-net11.md) settled that Aspire 17.0.1 runs on SDK 11.0.100 but explicitly left
**"Aspire orchestrates containers successfully" unproven**. Proving it turned up three API and
configuration facts that were not guessable from the Aspire templates in circulation.

## Decision

### Projects are referenced by path, not by generated type

Aspire 17 **obsoleted `AddProject<Projects.X>(name)`** in favour of
`AddDotnetProject(name, path)` from the separate **`Aspire.Hosting.Dotnet`** package. The compiler
error is explicit: *"There is no generic AddDotnetProject&lt;TProject&gt;; pass the project path
instead of the TProject type."*

This trades a compile-time guarantee for a runtime one: a mistyped path now builds cleanly and
fails only when the AppHost runs, or minutes into an end-to-end test. So
`tests/Architecture.Tests/AppHostWiringTests.cs` parses `Program.cs` and asserts every `.csproj`
path in it resolves, that all four service names `PLAN.md` 0.6 lists are wired, and that the broker
image tag is pinned rather than `latest`. That is a docker-free check measured in milliseconds.

`Projects.AppHost` **is** still generated for a project that references the AppHost, so
`DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>()` works unchanged.

### Every service declares an HTTP endpoint

Aspire injects `ASPNETCORE_URLS` only for a project that declares an endpoint. Without one, all
four services inherit Kestrel's default and fight over it:

```
Unhandled exception. System.IO.IOException: Failed to bind to address
http://127.0.0.1:5000: address already in use.
```

Each service therefore calls `.WithHttpEndpoint()` with no fixed port, so Aspire assigns a free one.

All four are **web hosts**, not plain workers, including the two that do nothing yet. `PLAN.md` 0.6
says to "wait for health", and health is served over HTTP; a stub that exits immediately would also
show up as a crashed resource rather than a healthy one.

### Mosquitto needs its config mounted

Mosquitto 2.x refuses remote and anonymous connections by default. The broker starts, looks
healthy, and then rejects every client with *"Connection Refused: not authorised"* - which reads
like a client bug. `listener 1883 0.0.0.0` + `allow_anonymous true` is mounted into both the
AppHost's container and the integration fixture's, pinned to the same `2.0` tag so the test
exercises the broker the system actually runs.

### No Postgres data volume

Phase 0 persists nothing, and a volume outliving a run leaks state between runs - the same reason
the broker runs with `persistence false`. Phase 2 can add one alongside an explicit migration step.

## Consequences

- `dotnet run --project src/AppHost` needs a container runtime. That is a user action
  ([0012](0012-docker-boundary.md)); nothing here can arrange it.
- `aspire.config.json`, which Aspire writes beside the AppHost on first run, is **gitignored**: it
  holds machine-local settings. This closes the item [0032](0032-aspire-on-net11.md) left open.
- Aspire creates the `telemetry` database from a default `CREATE DATABASE` script, and its health
  check polls before that script runs, so every startup logs a few
  `FATAL: database "telemetry" does not exist` lines. **This is startup noise, not a fault** - it
  was misread as a failure once. The end-to-end fixture waits for that resource to report healthy
  and does reach it.
- The end-to-end fixture waits on **every** resource, infrastructure included, not just the four
  services. Waiting only on services let an earlier run go green while Postgres was unhealthy, and
  `PLAN.md`'s criterion is that the AppHost brings *everything* up healthy. A deliberately bogus
  resource name was used to confirm the wait actually fails rather than passing vacuously.

## Enforcement

- `tests/EndToEnd.Tests/` - the AppHost fixture starts the real orchestration and waits for every
  resource; `PipelineTests` asserts health over HTTP, a batch reaching ingest, and the trace
  linkage.
- `tests/Architecture.Tests/AppHostWiringTests.cs` - the path and naming guards above.
- CI's `docker-tests` job no longer passes `--ignore-exit-code 8`. These categories now contain
  real tests, so "zero tests ran" means a broken filter and must fail.
