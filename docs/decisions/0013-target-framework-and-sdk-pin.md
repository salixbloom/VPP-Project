# 0013. `net11.0`, SDK pinned to 11.0.100

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Determinism is a correctness property here, not a nicety, so the toolchain must not drift. The
machine has SDKs 9.0.302 and 11.0.100 installed - no 10.x. The latest .NET is 11.

## Decision

- Target framework: **`net11.0`**, set once in `Directory.Build.props`.
- `global.json` pins the SDK to **11.0.100** with `"rollForward": "disable"`.

Per-project `TargetFramework`, `Nullable` and `ImplicitUsings` were stripped from all 22 csproj
files so `Directory.Build.props` is the single owner.

## Consequences

- A different SDK on another machine fails loudly rather than silently building differently. CI uses
  `actions/setup-dotnet` with `global-json-file`, so the runner matches exactly - verified green.
- Bumping the SDK is a deliberate, single-line change with a visible diff.
- ~~**Known friction:** Aspire's docs state "The .NET 10.0 SDK is required for C# AppHosts"...~~
  **RESOLVED** - see [0032](0032-aspire-on-net11.md). Aspire **17.0.1** builds and starts on SDK
  11.0.100, measured with a probe AppHost. The doc line was read when Aspire was at v13 and is
  stale. No side-by-side SDK install is needed.

## Enforcement

`global.json` with `rollForward: disable` is self-enforcing - a mismatched SDK refuses to build.
