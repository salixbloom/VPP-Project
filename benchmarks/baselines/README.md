# Stored benchmark baselines

The original units benchmark records local measurements from Phase 0. Phase 1.15
adds serial city scale, publisher and event-queue workloads. Reproduce the
measurements with the same .NET SDK and compare runs on the same host when tuning.

## CI gates

| Check | PR and integration push | Nightly |
| --- | --- | --- |
| Serial simulation allocations | Step kernel and 10,000-home windows must allocate 0 B | All three scale windows and the serial device and city kernels must allocate 0 B |
| Queue and publisher | Both queue cases must allocate 0 B. Both queue and publisher means must stay within three times the stored means | Same cases and gates |
| Engine throughput | 10,000-home minimums and same-run engine ratio | Minimums and ratio at 10,000, 100,000 and 1,000,000 homes |

The reference floor is **1.2 million home-steps per wall second** and the event
engine floor is **2.1 million** at each scale. Each mean must stay within three
times its stored time, and event time must be at most **85%** of reference time
in the same run. The desktop baselines ran at about 4.4–4.6 million and 7.8–8.2
million home-steps per wall second. The gates allow for shared runner variation
while checking absolute capacity and a measurable advantage from event scheduling.

The allocation gate permits `ParallelStep` to allocate its parallel orchestration
objects and `PublishCircuitBatch` to construct MQTT messages. These exceptions
apply to those named measurements. The publisher benchmark uses a local completion
callback. Mosquitto delivery and backlog recovery are measured by the integration test.

## Reproduce the performance suite

~~~bash
dotnet run -c Release --project benchmarks/Sim.Benchmarks -- --filter '*'
bash scripts/check-benchmark-allocations.sh BenchmarkDotNet.Artifacts/results
dotnet run -c Release --project benchmarks/Sim.Benchmarks --no-build -- --check-throughput full BenchmarkDotNet.Artifacts/results benchmarks/baselines
~~~

Pass `smoke` to the gate for the 10,000-home comparison and both queue and
publisher sizes. The throughput gate requires each expected case to be measured
and rejects missing, invalid and duplicate rows. Use the workflow's smoke
filters when running that subset locally.

## Serial city scale

`CityScaleBenchmarks` uses the seeded synthetic generator at 10,000, 100,000 and
1,000,000 homes with the same topology proportions and adoption rates. Each
engine uses one worker. Each measured invocation advances 20 simulated seconds
through the same evening schedule, weather transition and grid broadcasts. The
fixture rebuilds state, seeds batteries at half charge and completes the first
tick before timing starts. The appliances and meters update each simulated second.

[City scale results](CityScaleBenchmarks.md)

## Publisher and event queue

Measured locally on December 13, 2026 on an Intel Core i7-12700K with Windows 11
build 26300.10248, .NET SDK 11.0.100 and BenchmarkDotNet 0.16.0-preview.2. Each
case used one process, three warmups and eight measured iterations.

| Workload | Size | Mean | Managed bytes per operation |
| --- | ---: | ---: | ---: |
| Serialize and hand off a circuit batch | 100 readings | 2.895 μs | 208 B |
| Serialize and hand off a circuit batch | 1,000 readings | 28.477 μs | 208 B |
| Peek, dequeue and reschedule 256 events | 500 queued homes | 16.49 μs | 0 B |
| Peek, dequeue and reschedule 256 events | 5,000 queued homes | 21.63 μs | 0 B |

The publisher invokes the same serialization and MQTT message construction
method as Sim.Host, with a prebuilt telemetry batch and pooled serialization
buffer. The queue benchmark pre-sizes the same .NET priority queue used by the
household calendar and measures repeated changes in deadline order.

[Publisher CSV](CityPublisherBenchmarks.csv) · [Queue CSV](EventQueueBenchmarks.csv) · [Profiling guide](../../docs/profiling.md)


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
