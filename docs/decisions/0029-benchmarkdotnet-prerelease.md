# 0029. BenchmarkDotNet must be 0.16.0-preview.2 on .NET 11

- **Status:** Accepted (confirmed by the repo owner, 2026-12-09)
- **Date:** 2026-12-09

## Context

Running the first real benchmark revealed that **BenchmarkDotNet 0.15.8 - the latest stable release -
cannot run on .NET 11 at all**. It throws before any benchmark executes:

```
System.NotImplementedException: GetRuntimeVersion not implemented for NotRecognized
   at BenchmarkDotNet.Extensions.RuntimeMonikerExtensions.GetRuntimeVersion(RuntimeMoniker)
   at BenchmarkDotNet.Validators.DotNetSdkValidator.ValidateCoreSdks(...)
   at BenchmarkDotNet.Toolchains.CsProj.CsProjCoreToolchain.Validate(...)
```

The `[InProcess]` toolchain does **not** avoid it - the validator runs regardless. Multi-targeting
the benchmark project to `net10.0` is not available either, because it references `net11.0`
`Sim.Core`.

This blocks more than one benchmark: `PLAN.md` relies on BenchmarkDotNet for the zero-allocation
gate (1.2, 1.15), the performance regression gate (0.2, 1.15) and the throughput floors at each
scale.

## Decision

Pin **`BenchmarkDotNet` 0.16.0-preview.2**, a prerelease. It recognises .NET 11 and runs correctly -
verified producing a full results table with `MemoryDiagnoser` on both the `ShortRun` and
`InProcess` jobs.

## Consequences

- Benchmarks work at all, which they otherwise would not. There is no stable version that does.
- **This is a prerelease dependency in the performance-measurement path.** The owner accepted it
  explicitly, the alternative being no measurement at all, and `PLAN.md` treats unmeasured
  performance claims as unacceptable. **Move to 0.16.0 stable as soon as it ships** - this record
  should then be superseded rather than edited.
- A prerelease may change its API or its numbers between previews, so a stored performance baseline
  taken under a preview should be regenerated when the stable release lands rather than compared
  across versions.
- `Directory.Packages.props` now contains a prerelease version, which is otherwise against the
  spirit of pinning for reproducibility - the version is exact, so restores stay reproducible.

## Enforcement

The benchmark project builds and runs; a regression would show up as the same
`NotImplementedException` immediately.
