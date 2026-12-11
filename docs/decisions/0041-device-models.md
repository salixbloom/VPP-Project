# 0041. The device models, and what the tests found

- **Status:** Accepted
- **Date:** 2026-12-11

## Context

`PLAN.md` 1.4 asks for five behind-the-meter devices - battery, EV charger, solar PV, water heater,
base load - with seventeen named tests. Most of each model is arithmetic with one right answer. This
record covers the places where it was not, and the four defects the tests found, two of them in the
models and two in the tests themselves.

## Decision

### 1. Every model takes its driving input rather than modelling it

The same split 1.3 used for outdoor temperature, applied consistently:

| Model | Takes as input | Owned by |
|---|---|---|
| Solar PV | plane-of-array irradiance | 1.8 (weather) |
| EV charger | arrival, departure, energy needed | 1.6 (occupants) |
| Water heater | hot-water draw as energy | 1.6 (occupants) |
| Base load | the daily shape, and the noise draw | data; 1.5 (RNG) |
| Battery | the home's net load, the dispatch command | the engine; Phase 3 |

The alternative - a clear-sky model here, a commute pattern there - would duplicate what those
sections must build and then disagree with them. It would also make the device models untestable in
isolation, since each test would have to stand up a weather or occupancy model first.

**Base load's noise is supplied rather than drawn** for a sharper reason: decision 0008 reserves the
engine's RNG for 1.5, which has to choose it against published reference vectors for thread and
order independence. Drawing randomness here would pre-empt that and make base load the one device
whose determinism rested on a different generator.

### 2. Battery losses are charged twice, because PLAN's own test says so

`PLAN.md` 1.4's conservation test reads "energy in × charge efficiency − energy out ÷ discharge
efficiency = change in stored energy". That fixes the convention: losses apply on the way in *and*
on the way out, not once.

It matters beyond bookkeeping. A 90% round trip expressed as 0.95/0.95 and a 90% round trip applied
once as 0.90 give the same round trip but **different intermediate states of charge** - and the
intermediate state is what a dispatch decision reads when deciding whether a fleet can deliver.

### 3. Clamping order, and dispatch as an ordinary request

A request is limited by rated power, then by the energy actually available in the step, and only
then converted through efficiency. Any other order lets a device exceed a rating or cross its
reserve floor for one step before correcting, and a one-step violation is exactly what 1.4's
bounding property tests forbid.

A VPP dispatch goes through the same clamps as any other request. That is what decision
[0039](0039-step-order-and-determinism.md)'s step 4 relies on - dispatch is applied *before* physics
precisely so physics gets the last word - and **curtailment is reported rather than discarded**,
because a VPP told "yes" and silently given less cannot close the loop in Phase 3's settlement.

### 4. Smoke and snow stay separate; the water-heater tank does not

Two modelling choices in opposite directions, for the same underlying reason: keep the distinctions
that change a decision, drop the ones that do not.

**PV keeps smoke and snow as separate factors.** Wildfire smoke derates the whole city at once for
days - a correlated, fleet-wide loss. Snow is a near-total cutoff on one roof that clears at
different times depending on pitch. Collapsing them into one "weather" number would lose the
difference between a correlated loss and an uncorrelated one, which is the whole question when
sizing reserve.

**The water heater is one well-mixed node**, not a stratified tank. A stratified model would predict
the end of a long shower better, but it needs several nodes per home - several million extra state
values at the target scale - and a draw profile in litres per minute, which 1.6 does not provide.
The single node answers energy over minutes and hours, which is what a VPP dispatches on. **It will
understate the moment a shower runs cold**, and that limitation is recorded rather than discovered
later.

### 5. EV flexibility is slack, so slack is a public question

`MinimumPowerToMeetDeadlineKw` and `CanStillMeetDeadline` are part of the model's surface, not
internals. The flexibility a VPP can take from a vehicle is the gap between "enough time" and "only
just enough time", and Phase 3 has to be able to ask which case it is *before* curtailing rather
than discovering afterwards that a driver was left short.

Past the deadline with energy still owed, the minimum-power question returns **infinity** rather
than a large finite number: a finite answer reads as "charge harder" when the truthful answer is
"too late".

## What measurement changed

### A real energy-creation bug in the battery

`PLAN.md` 1.4's conservation property test, run through CsCheck, failed on its first execution. The
reserve floor was clamped as `Math.Max(stored - drawn, ReserveFloorKwh)`, which **raises** the state
of charge of a battery sitting below its own floor - a legal state, since the floor is a discharge
limit rather than a physical bound, and reachable by raising the floor on an installed pack.

Found at 0.698 kWh stored against a 2.037 kWh floor: zero metered power out, and **1.34 kWh
invented from nothing**. The floor is now only ever as high as where the battery already was.

The uncomfortable detail: the bounds property test in the same file already handled this case
correctly, with `floor = Math.Min(spec.ReserveFloorKwh, storedKwh)`. I anticipated the state in the
test and then did not handle it in the code.

### A wrong constant factor in base load, caught by the integration check

Base load's power formula was written as `mean × weight × N / N`, which reduces to `mean × weight` -
understating every home's load by a factor of the interval count, 24× for an hourly profile.

The check that caught it is not the one `PLAN.md` names. A **mean over many noisy homes converges
neatly on the wrong number** if the shape is scaled by a wrong constant, so the statistical test as
specified would have passed. What caught it was a single **noiseless** home integrated over a full
day and compared against the requested daily energy - an exact identity with no statistics in it.
Three tests fail with the factor removed; none of them is the mean-over-homes test alone.

### A monotonicity test satisfied by a constant - for the second time

Making `DeliverableEnergyKwh` ignore capacity entirely left **all fifteen** metamorphic tests
passing. "Doubling capacity never reduces deliverable energy" is a `>=` assertion, and a constant
satisfies it.

This is the same weakness found in 1.3's COP derate test one item earlier
([0040](0040-thermal-model-and-hvac.md)). Both metamorphic tests here now carry a **strictness
guard**: the smallest pack is energy-limited, so it must deliver strictly *less* than the largest.
With the guard the capacity-blind probe fails all three rows, and the PV test carries the same
guard - full obscuration must give exactly nothing, and clear sky must give something.

**Standing rule from two occurrences: a "never decreases" assertion needs a companion assertion that
something actually moves.**

### Two test-arithmetic errors of my own

Both were my tests being wrong rather than the code, and both are the same mistake - a plausible
round number instead of a derived one.

- The EV "just enough time" case used a 4.5-hour dwell, when 30 kWh at 90% efficiency over a 7.4 kW
  charger needs **4.505** hours. Marginally infeasible, not marginally feasible. The dwell is now
  derived from the arithmetic with an explicit 2% margin.
- The water-heater curtailment test used a 0.05 kWh/minute draw - 3 kWh/h continuously, about ten
  times a real household's average - so the tank legitimately drained to 21 °C in two hours. The
  draw is now 0.005 kWh/min, about 7 kWh/day, with the daily figure stated.

### Figures

| Gate | After 1.3 | After 1.4 |
|---|---|---|
| `Sim.Core` line coverage | 93.39% | **94.74%** |
| `Sim.Core` branch coverage | 90.45% | **91.81%** |
| `Sim.Core` mutation score | 81.15% | **82.12%** (break 75) |
| Push-tier tests | 273 | **325** (1 skipped) |

## What 1.4 does not do

**Base load has no ResStock data.** The model is complete; the profile is a documented synthetic
stand-in shaped like a published residential curve. Nothing here downloads ResStock, and `AGENTS.md`
forbids fetching external data as a build step. Supplying real profiles is a data change rather than
a code change, and 1.13 owns validating shapes against actual Spokane data.

**Nothing is wired into the engine.** `City` still carries no per-home archetype or device state, so
the reference engine's steps 3 and 5 remain the stubs 0039 describes. 1.3 deferred this to 1.4 on
the argument that the state layout should be done once for all device kinds rather than for HVAC
alone - that argument still holds, and all five device kinds now exist, so the layout can finally be
designed against the full set rather than guessed. It is the largest open item in Phase 1 and the
natural next piece of work.

A new `Conservation` row was added to `PLAN.md`'s category table: PLAN uses the word as a category
for the water-heater test but the table never listed it. CI's push tier excludes only Integration,
EndToEnd, Validation and Performance, so these tests were running either way - the table was simply
incomplete.

### Nothing in 1.3 or 1.4 is covered by a benchmark

Worth stating plainly, because CI's green "Benchmark smoke" job invites the opposite conclusion. No
benchmark source references `Sim.Core.Thermal` or `Sim.Core.Devices` at all - the only benchmark is
`StepKernelBenchmarks`, which exercises the aggregation kernel, and that kernel does not touch a
thermal or device model because nothing is wired into the engine yet. So the allocation gate passing
says nothing whatever about this code.

That matters for two claims made earlier and not measured: that the exact exponential update's one
`Math.Exp` per home per step is affordable (record [0040](0040-thermal-model-and-hvac.md)), and that
these models are allocation-free in the step loop. Both are plausible and neither is verified.
1.15 owns performance, but the honest position today is that the per-device cost is **unknown**
rather than known-and-acceptable, and it will stay unknown until the engine wiring gives a kernel
that actually calls them.

## Enforcement

- `tests/Sim.Core.Tests/BatteryTests.cs` - conservation, both bounds, the rated-power and full-pack
  discharge tests, and the two metamorphic tests with their strictness guards.
- `tests/Sim.Core.Tests/SolarPvTests.cs` - bounds, clipping reconciliation, night, and the smoke and
  snow metamorphic test.
- `tests/Sim.Core.Tests/EvChargerTests.cs` - the two bounding properties and both deadline cases,
  including the refusal.
- `tests/Sim.Core.Tests/WaterHeaterTests.cs` - conservation, safe limits, derived recovery time, and
  the cycling and curtailment behaviours.
- `tests/Sim.Core.Tests/BaseLoadTests.cs` - non-negativity, profile normalisation, the exact
  noiseless integration and the mean over many homes.
