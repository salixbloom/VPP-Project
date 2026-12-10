# Stored benchmark baselines

`PLAN.md` 0.7 asks for "a placeholder benchmark wired into CI and a stored baseline". This is the
stored baseline. Read this before treating any number here as a target.

## What is gated, and what is not

| Measure | Gated in CI? | Why |
|---|---|---|
| **Allocations** | **Yes** | `0 B` is `0 B` on every machine. `PLAN.md` 1.2 and 1.15 require step kernels not to allocate, so a kernel that starts allocating is a real regression regardless of hardware. |
| Absolute times (`Mean`) | **No** | A reference point only. |
| Ratios between benchmarks | Not yet | Machine-independent in principle, but meaningless until there is something to compare. 1.15 owns this. |

**Absolute times are deliberately not a gate.** The numbers below were measured on a 12-core
i7-12700K desktop; CI runs on a shared GitHub-hosted runner whose throughput varies between runs
and whose hardware differs from any developer machine. A threshold on `Mean` calibrated here would
either fail constantly on CI or be loosened until it caught nothing - and a gate that is routinely
overridden is worse than no gate, because it teaches people to ignore a red build.

What the stored times *are* good for: noticing an order-of-magnitude change when someone runs the
benchmark locally, and giving 1.15 a starting point when it builds a real regression gate (which
needs either a dedicated runner or ratio-based comparison, both out of scope for Phase 0).

## How to reproduce

```
dotnet run -c Release --project benchmarks/Sim.Benchmarks -- --filter '*UnitsBenchmarks*'
```

Then, to check the gate the way CI does:

```
bash scripts/check-benchmark-allocations.sh BenchmarkDotNet.Artifacts/results
```

## How to update a baseline

Deliberately, never as a side effect of a failing run:

1. Run the benchmark on a quiet machine with nothing else competing for CPU.
2. Copy the `-report-github.md` and `-report.csv` from `BenchmarkDotNet.Artifacts/results/`.
3. Commit them together with the environment block, and say in the commit message *why* the numbers
   moved. "Regenerated the baseline" is not a reason.

## Current baseline

Measured 2026-12-09 on:

```
BenchmarkDotNet v0.16.0-preview.2, Windows 11 (10.0.26300.9974)
12th Gen Intel Core i7-12700K 3.61GHz, 1 CPU, 20 logical and 12 physical cores
.NET SDK 11.0.100, .NET 11.0.0, X64 RyuJIT x86-64-v3
IterationCount=10 LaunchCount=1 WarmupCount=3 RunStrategy=Throughput
```

| Method | Mean | Ratio | Allocated |
|---|---:|---:|---:|
| `EnergyFromPower` | 9.307 μs | 1.00 | 0 B |
| `SplitImportExport` | 7.526 μs | 0.81 | 0 B |
| `PowerEnergyRoundTrip` | 9.599 μs | 1.03 | 0 B |

Each figure is for 4096 elements, so roughly 2.3 ns per element for `EnergyFromPower`.

### One result worth recording, because it contradicts the obvious guess

`SplitImportExport` is the **fastest** of the three, at 0.81x the baseline - despite being the
branch-heavy one, and despite the source comment that originally described it as the expensive
case. Two comparisons and a subtraction beat a multiply-and-divide: `EnergyFromPower` divides by
3600, and division is the slowest operation in the set. The branches are also perfectly predictable
for a fixed input array, so they cost almost nothing here.

The practical consequence is that **the branchless rewrite of the import/export split is not worth
doing** on this evidence - it would optimise the cheapest of the three. If that optimisation is ever
proposed, this is the measurement to point at. Note the caveat: a fixed input array makes the
branches far more predictable than real alternating load would, so the figure is a lower bound on
the branch cost, not a general claim.
