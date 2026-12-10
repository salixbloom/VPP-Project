# 0039. The step order, and how determinism survives parallelism

- **Status:** Accepted
- **Date:** 2026-12-10

## Context

`PLAN.md` 1.2 asks for the reference engine's step order to be "documented in code and in a decision
record", and for three properties that pull against each other: `Parallel.For` over regions, zero
allocations inside the step loop, and identical results at 1, 2, 4 and N threads. The last two are
where the design is actually decided; the order itself is mostly a matter of writing down why each
step precedes the next.

## Decision

### 1. The step order, and what each position buys

| # | Step | Owned by | Why here |
|---|---|---|---|
| 1 | Sample weather | 1.8 | Everything downstream reads it, so it must be this tick's value, not last tick's. |
| 2 | Occupant events | 1.6 | Occupants react to weather (opening windows, going out), and set the demand controllers respond to. |
| 3 | Local controllers choose device power | 1.3, 1.4 | After occupants, because a thermostat setpoint change is an occupant act. |
| 4 | Apply VPP dispatch overrides | Phase 3 | **After** local control so an override wins, and **before** physics so the override is what gets integrated. Either side of those and dispatch would be decorative. |
| 5 | Integrate physics | 1.3, 1.4 | Turns the chosen power into state change over the step. |
| 6 | Compute home net load | **1.2** | The signed sum of the devices' power, after they are final. |
| 7 | Aggregate transformer → circuit → substation | **1.2** | Needs every home's net load, so it cannot overlap step 6. |
| 8 | Grid checks | 1.9 | Needs the aggregates to compare against limits. |
| 9 | Publisher decides what to report | 1.11 | Last, because report-by-exception (decision 0009) compares the finished state against what was last sent. |

**Reordering changes results**, which is why this is a record and not a comment: a controller that
runs before weather sees stale weather, and dispatch applied before local control is silently
overwritten.

**Steps 1-5 and 8-9 are stubs at 1.2.** That is deliberate, and the same reasoning as
[0036](0036-test-city-builder-deferred.md): writing placeholder physics would invent behaviour the
later sections are meant to derive, and once written it would be indistinguishable from the real
thing. 1.2 implements the frame and the parts it owns - 6 and 7.

### 2. Determinism comes from a serial roll-up, not from luck

Floating-point addition is not associative, so the same values summed in a different order give a
different answer, and the order parallel workers finish in is not reproducible. Decision 0008 makes
thread-count independence a hard requirement. So:

- **Regions own disjoint home and transformer ranges.** Each worker writes only its own slots, so
  there are no locks and no false sharing (decision 0006's contiguous-range property is what makes
  this possible).
- **Region boundaries must align with transformer boundaries**, validated by
  `RegionPartition.Validate`. A boundary mid-transformer would have two workers accumulating the
  same transformer slot.
- **Circuit and substation totals are rolled up serially, in index order, after the parallel
  phase.** This is the load-bearing decision. Accumulating them inside the parallel phase would be
  faster and would break both thread-count independence *and* partition invariance, because
  substations span circuits and therefore span regions.

### 3. The partition is a separate concept from the circuit

Decision 0006 makes the circuit the unit of parallelism, and `RegionPartition.PerCircuit` is the
default. But 1.2 requires a metamorphic test that splitting a circuit into two regions changes
nothing, and that is untestable if the partition *is* the circuit - there would be nothing to vary.
`RegionPartition.SplitCircuits` exists for that test.

## What measurement changed

### Zero allocations: true of the kernel, false of the orchestration

Measured 2026-12-10 with `MemoryDiagnoser`:

| Benchmark | Mean | Allocated |
|---|---|---|
| `SerialStep` - the kernel, no `Parallel.For` | 1.634 μs | **0 B** |
| `ParallelStep` - the same work via `Parallel.For` | 3.225 μs | **2,483 B** |

So `PLAN.md` 1.2's "zero allocations inside the step loop" **holds for the step kernel and does not
hold for the parallel path**: `Parallel.For` allocates per call. At 86,400 steps per simulated day
that is roughly 210 MB of garbage, and more under "as fast as possible". The `PLAN.md` item is
therefore ticked as **partial**, with the figure stated, rather than ticked as if the whole loop
were allocation-free.

Two consequences recorded rather than acted on, both for `PLAN.md` 1.15:

- A fork-join with pre-allocated worker threads and a barrier would remove the per-call allocation.
  That is a performance change and 1.15 owns performance; doing it now would be optimising before
  there is a scale measurement to justify it.
- `ParallelStep` is **1.97x slower than serial** on this 320-home city. Parallel overhead dominates
  at small scale, which is expected and is why the default partition being per-circuit is not
  automatically the right call at every city size.

`scripts/check-benchmark-allocations.sh` now carries a named exception for `ParallelStep` with that
figure. Exceptions are listed individually and probed: an unlisted allocating benchmark still fails.

### The determinism test is a probabilistic backstop, and weaker than it looks

Injecting a genuine cross-region race - a substation total accumulated in the parallel phase, where
several regions share the slot - the thread-count test caught it on **two process runs out of
three**. Repeating the comparison eight times *within one process* did not improve that at all: the
miss correlates with the process, because whether `Parallel.For` actually runs regions concurrently
depends on thread-pool state at start-up. The repetitions were removed again, having measurably
bought nothing.

The honest position: **the structural argument is the protection** - disjoint ranges plus a serial
roll-up - and the test is a backstop that catches such a bug about two runs in three, which is good
cumulative cover across many pushes and is not a substitute for the structure.

A different injection (accumulating *circuit* totals in parallel) was caught by a different test
entirely - "stepping twice does not accumulate" - and not by the determinism test, because with one
region per circuit there is no sharing and so no race. Worth knowing when reading these tests: they
overlap unevenly.

### A fixture that made two tests prove nothing

The first version of the parallelism fixture built a city with **no devices**, so every net load was
zero and the determinism and metamorphic tests were hashing the hash of zeros. Both passed while
proving nothing. It was caught by a deliberate sensitivity guard -
`The_state_hash_responds_to_the_state` - which asserts that a different device power yields a
different hash, that some load is non-zero, and that both signs appear. That guard is now permanent,
because the two tests it protects are 1.2's headline properties.

### The metamorphic test's power, unlike the determinism test's, is reliable

Worth stating alongside the caveat above, because the two are easy to lump together. Injecting a
realistic partition-dependent bug - each transformer summing its *region's* home range instead of
its own - `Splitting_circuits_into_more_regions_changes_nothing` failed **deterministically**, as did
the conservation test. That is the difference between the two: a partition bug is a logic error and
shows every run, while a race only shows when it manifests. So the metamorphic test is a dependable
guard and the thread-count test is cover.

### A validator that failed with the wrong exception

`RegionPartition.Validate`'s failure paths were untested when 1.2 was first written - the engine only
ever constructs valid partitions, so nothing exercised them. Writing those tests found a bug in it:
given a partition built for a *larger* city, it indexed past the end of the city's arrays before
reaching its own count checks and threw `IndexOutOfRangeException`, telling the reader nothing about
what disagreed. A bounds check now runs before any dereference and the message names the mismatch.
The lesson is narrow and repeatable: **a validator whose rejections are untested is not known to
reject anything** - and this one is the safety net the entire lock-free design rests on.

## Enforcement

- `tests/Sim.Core.Tests/ReferenceEngineTests.cs` - 1.2's required tests, plus the sensitivity guard
  above.
- `RegionPartition.Validate` - rejects a partition that does not tile the city, whose boundaries cut
  a transformer, or that was built for a different city. Its rejections are tested in
  `tests/Sim.Core.Tests/RegionPartitionTests.cs`.
- `benchmarks/Sim.Benchmarks/StepKernelBenchmarks.cs` and
  `scripts/check-benchmark-allocations.sh` - the kernel stays at zero allocations.
