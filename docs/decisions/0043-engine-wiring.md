# 0043. Wiring the models into the engine

- **Status:** Accepted
- **Date:** 2026-12-11
- **Closes:** the integration 1.3 deferred to 1.4, and 1.4 deferred again

## Context

`PLAN.md` 1.3 built the thermal model and 1.4 built five device models, and **neither was connected
to anything**. The reference engine's steps 3 and 5 - "local controllers choose device power" and
"integrate physics" - were the stubs decision
[0039](0039-step-order-and-determinism.md) describes. Every conservation and determinism property
1.2 established was therefore true of an engine that computed nothing: tests injected device power
and watched the aggregation sum it.

1.3 deferred the wiring to 1.4 arguing the per-home state layout should be designed once for all
device kinds. 1.4 deferred it again. This record closes it.

## Decision

### Per-home archetype in the city, and format version 2

`City` gains a per-home index into `HomeArchetype.All`, written and read by `CityFile` at **format
version 2**. There is deliberately no migration from version 1: a city is a pure function of its
parameters and seed (decision [0038](0038-city-generation.md)), so regenerating is cheaper and safer
than migrating.

An index rather than the parameters themselves - a handful of archetypes shared across a million
homes, so per-home cost is 4 bytes and a recalibration in 1.13 edits one table instead of every
city file. `CityParameters.ArchetypeMix` makes the housing mix a generation parameter, which it has
to be: the share of homes on resistance heat versus heat pumps versus gas is the single largest
driver of the winter peak.

The generator assigns archetypes with `SplitMix64` on a stream of its own, **not** with `SimRandom`.
That boundary is deliberate and both records are explicit about it: 0038's generator is for offline,
single-threaded generation whose only hard requirement is a byte-identical file;
[0042](0042-philox-counter-based-rng.md)'s is for the engine, which additionally needs to be safe
from any thread in any order.

### Per-home thermal state, seeded at the comfort setpoint

`SimState` gains per-home indoor temperature and thermostat mode - the latter is hysteresis memory,
not just an output. Indoor temperature starts at each home's **own** archetype comfort setpoint
rather than a single global number, so a run does not open with every home in a recovery transient
that has nothing to do with the scenario.

### The battery runs in a second pass

Self-consumption is defined against the home's net load *excluding* the battery, so it cannot be
decided until every other device has chosen. Running it in one pass would make the answer depend on
the order device tables happen to appear in the city file - exactly the hidden ordering dependence
decisions 0008 and 0039 exist to eliminate.

### Weather is still an input

`SimState.OutdoorC` and `IrradianceWPerM2` are set from outside. Step 1 remains a stub because 1.8
owns the weather model and `Sim.Weather` is empty. The engine therefore drives real physics against
a caller-supplied environment, which is the same split 1.3 and 1.4 use for every driving input.

### What is still not wired

**The EV charger.** It needs an arrival/departure session and 1.6 owns occupant behaviour. Its power
stays at zero. Giving it an invented commute would be the mistake [0036](0036-test-city-builder-deferred.md)
avoided twice.

**Hot-water draws and internal gains** are likewise zero, for the same reason - both are occupant
behaviour. The water heater still cycles on standby loss, which is a real load.

## What measurement changed

### The wiring broke 1.2's zero-allocation guarantee, and the benchmark caught it

`SerialStep` went from **0 B to 5 KB per step**. The allocation gate permits only `ParallelStep`, so
this would have failed the next nightly.

Two causes, both the same mistake in different clothes - building an immutable thing inside a hot
loop:

| Cause | Why it allocated |
|---|---|
| `HomeArchetype.All` | the property body was `new[] { ... }`, so **every read allocated a fresh array** - twice per region per step |
| `DeviceSpecs.*` | `BatterySpec` and friends are records, i.e. reference types, so every `with` expression was a heap allocation per device per step |

Fixed by caching the archetype array in a static field and precomputing device specs once in the
engine constructor. The nameplates they derive from never change, so there was never a reason to
rebuild them.

| Benchmark | 1.2 (stubs) | Wired, before fix | Wired, after fix |
|---|---|---|---|
| `SerialStep` allocated | 0 B | 5 KB | **0 B** |
| `ParallelStep` allocated | 2,483 B | 7.25 KB | **2,321 B** |

**This is the benchmark gate doing exactly the job 1.2 built it for**, and it is worth noting that
CI's smoke run would not have caught it: CI runs only `UnitsBenchmarks`, so the step kernel is
measured nightly. It was found here by running it deliberately.

### Parallelism now pays, reversing 1.2's finding

| Benchmark | 1.2 (stubs) | Wired |
|---|---|---|
| `SerialStep` | 1.634 μs | 39.29 μs |
| `ParallelStep` | 3.225 μs | 17.46 μs |
| Parallel vs serial | **1.97× slower** | **2.25× faster** |

1.2 measured the parallel path as nearly twice as slow and recorded that overhead dominates at small
scale. With real physics in the kernel there is finally enough work per region to pay for the
fork-join. The earlier figure was not wrong; it was a measurement of an engine that did nothing.

### Decision 0008's thread-count independence survived

The main risk of doing the wiring. The live models draw randomness inside `Parallel.For`, and 1.2's
determinism test plus a new one covering indoor temperature both produce identical hashes at 1, 2,
4, `ProcessorCount` and unlimited threads, and under a split partition. **This is why 1.5 was done
first**: a sequential generator here would have made results depend on the order regions ran, and
the failure would have surfaced as an occasional hash mismatch rather than an obvious bug.

### Four of 1.2's tests were testing the stub

They injected device power and asserted it survived the step - true only while step 3 did nothing.
With local control live, the injected value is overwritten, so they now assert against what the
engine **computed**: aggregation still equals the sum of device power, and the values must be
non-zero so the assertions cannot pass vacuously.

The sensitivity guard needed the same treatment and is the sharper example. It perturbed device
power to prove the state hash responds to state - and once step 3 overwrote that power, it was
comparing two identical runs. **A sensitivity guard that had itself gone insensitive.** It now
perturbs outdoor temperature, which reaches the thermostat, the heat pump and the 1R1C integration.

### `TestCityBuilder` defaulted every nameplate to zero

Harmless while the engine was a stub; the moment power is derived *from* nameplates, a zero-rated PV
array exports nothing and a zero-capacity battery stores nothing. Any test using the defaults would
have been driving dead devices while passing. Defaults now mirror `CityGenerator.Nameplate`, because
a city built for a test should behave like a generated one.

### Figures

| Gate | After 1.5 | After wiring |
|---|---|---|
| `Sim.Core` line coverage | 94.6% | **95.34%** |
| `Sim.Core` branch coverage | 90.62% | **91.07%** |
| `Sim.Core` mutation score | 80.14% | **77.81%** (break 75) |
| Push-tier tests | 358 | **364** (1 skipped) |

**Mutation has now fallen for the third consecutive item: 82.12 → 80.14 → 77.81.** The margin over
the break threshold is **2.81 points**, down from 7. Each drop has the same cause - new code whose
outcomes are asserted but whose every branch is not - and the trend matters more than any single
figure: one more item like this fails the gate. That is the ratchet in 0037 working as intended, and
it is a flag for the next item rather than something to adjust away.

## Enforcement

- `tests/Sim.Core.Tests/EngineWiringTests.cs` - the engine producing load from models with nothing
  injected, PV exporting in sun, the battery absorbing a surplus, aggregates reconciling with every
  model live, and thread-count determinism with randomness drawn inside the parallel phase.
- `scripts/check-benchmark-allocations.sh` - `SerialStep` back at 0 B.
- 1.2's determinism, metamorphic and conservation tests, unchanged in intent and now running against
  a working simulation.
