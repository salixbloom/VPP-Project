# 0011. .NET runs on the host, everything else in a container

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

The inherited `AGENTS.md` carried a blanket container-first rule: never install system packages on
the host, supply all tooling from container images. The intent behind it is good - a pinned
toolchain, CI matching local, nothing installed implicitly. But this is a .NET repo whose test
strategy is itself container-driven (Testcontainers and Aspire both *start* containers), and
Microsoft documents the containerised Aspire path as costing additional CPU, memory, storage and
privileges, startup and I/O overhead, nested networking dependent on Docker-in-Docker config, and a
devcontainer template requesting 8 CPUs / 32 GB memory / 64 GB storage.

## Decision

Split the policy:

- **Host-native:** the .NET toolchain. Reproducibility comes from `global.json`
  ([0013](0013-target-framework-and-sdk-pin.md)), central package management with committed lock
  files ([0020](0020-package-management.md)), and deterministic builds.
- **Containerised:** everything else - Aspire-orchestrated infrastructure (Mosquitto, TimescaleDB),
  Testcontainers fixtures, `buf`, the Phase 1.7 data pipeline, Phase 1.9 power flow.
- **Never** install non-.NET system packages on the host: no `apt`, `pip`, `choco`, `winget`, or
  `npm -g` for project tooling.

## Consequences

- The .NET build is pinned and reproducible without paying Docker-in-Docker's cost to re-derive a
  guarantee `global.json` already provides.
- The rule's actual intent - nothing installed implicitly on the host - is preserved, since the SDK
  is pinned and no other tooling is installed.
- This is a **cost judgement, not a claim that the containerised path does not work**. It does, and
  upstream maintains it. Revisit if the Docker-in-Docker cost falls, or if host-SDK drift ever
  actually bites.
- One carve-out exists: `coverlet.console` is a .NET **local** tool in `dotnet-tools.json`
  ([0016](0016-coverage-tooling.md)) - pinned and in-repo, not a global host install.

## Enforcement

Review. `AGENTS.md` "Toolchain policy" states the rule and the sources.
