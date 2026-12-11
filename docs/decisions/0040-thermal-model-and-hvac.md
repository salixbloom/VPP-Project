# 0040. The thermal model, and the four things measurement changed

- **Status:** Accepted
- **Date:** 2026-12-10

## Context

`PLAN.md` 1.3 asks for a 1R1C thermal model with the exact exponential update, a thermostat with
deadband and schedules, a heat pump whose COP and capacity fall with outdoor temperature plus backup
resistance heat, and furnace/resistance/AC variants driven by the home's archetype. Ten tests are
named, across four categories.

Most of that is physics with one defensible answer. What needed deciding - and what this record is
for - is the handful of places where a plausible-looking choice is quietly wrong, and three of those
were found by running the model rather than by reasoning about it.

## Decision

### 1. The update is exact, and the reason is engine agreement, not accuracy

Forward Euler is conditionally stable: it needs `dt < R·C`. Home time constants here are 7-33 hours,
so 1 s steps (decision 0004) would be perfectly safe today. The exponential form was still chosen,
because **1.12's scenario runner and 1.14's event-driven engine are both free to take much longer
steps**, and an integrator that silently degrades at large `dt` would make those engines disagree
with this one for reasons having nothing to do with their logic - which is exactly what the
equivalence tests `PLAN.md` requires would then be unable to interpret. The exponential form is
unconditionally stable and exact at any step size, so step length becomes a performance choice
rather than a correctness one. Cost is one `Math.Exp` per home per step; 1.15 owns whether that
needs caching.

The seconds-to-hours conversion lives inside the model rather than at the call site. `R` in °C/kW
times `C` in kWh/°C gives a time constant in **hours**, and decision 0002 accepted that there is no
compile-time protection against a units slip - so the conversion is in one place, with the
dimensional reasoning written next to it.

### 2. Equipment is on/off unless it genuinely modulates - and the first draft got this wrong

The first version of `HvacEquipment` matched output to the holding load. That is wrong, and wrong in
a way that would have made one of 1.3's own tests vacuous: equipment supplying exactly the holding
heat drives the home to steady state **at** the setpoint, where it sits forever. The deadband would
never engage, the home would never cycle, and "thermostat holds temperature within its deadband"
would pass because nothing ever moved - the same vacuity that hit two of 1.2's headline tests
(decision [0039](0039-step-order-and-determinism.md)).

A gas furnace, a resistance baseboard and a single-speed heat pump are all on/off: they run flat out
and the thermostat's band is what stops them. Only an inverter-driven unit modulates, so only
`ColdClimateHeatPump` sets `Modulating`. The deadband test now asserts the home actually sweeps
across its band rather than merely staying inside it.

### 3. Backup heat comes in on droop, not on a schedule transition

`PLAN.md` says backup engages "below a cutoff and during setback recovery". The cutoff is
straightforward. "During setback recovery" is not, and the obvious reading - special-case the moment
the schedule steps up - is the wrong one: it would miss a home simply falling behind on a cold
evening, and fire spuriously on a recovery the compressor could manage alone.

The condition implemented instead is **droop**: the home sitting more than `SecondStageDroopC`
below its heating setpoint, which is how a real two-stage thermostat behaves and is observable
physics rather than a calendar event. Setback recovery is then the most common cause of droop rather
than a case in the code. Capacity deficit remains a separate condition, for the steady-state case
where the derated compressor cannot hold setpoint however long it runs.

On droop the element energises **fully**, not to the shortfall. That is what a second stage does,
and it is also the behaviour that makes a city's backup heat a single synchronised step in load -
which is the whole reason this matters to a VPP rather than being an efficiency detail.

### 4. Archetypes, not per-home parameters

Per-home R, C, COP curves and schedules would be tens of megabytes at the million-home target, drawn
from what is really a handful of housing types. Four shared archetypes plus a per-home index costs
4 bytes a home and keeps every calibratable number in one reviewable table.

**The order of `HomeArchetype.All` is a contract**: a per-home index refers to a position in it, so
appending is safe and reordering silently reinterprets every stored city.

The numbers are declared as conventions, not measurements - envelope figures corresponding to
roughly 350, 200 and 120 W/°C, equipment figures from the AHRI rating points published for every
unit sold. 1.13 is the item entitled to move them.

### 5. Schedules: a setback is just a window, and DST is not modelled

Night and away setbacks are windows with lower heating setpoints rather than a separate concept,
which is what makes recovery detectable at all - the controller sees the setpoint step.

Local time is an explicit argument, because decision 0003 makes sim time UTC seconds while people
set thermostats by the wall clock. **Daylight saving is deliberately not modelled.** A fixed offset
means a simulated Spokane summer runs an hour off local time, which shifts the evening peak by an
hour - that matters to 1.13's comparison against real load shapes, so it is recorded here rather
than left to be discovered. If it does matter, a time-zone-aware offset belongs with 1.12, which
owns the calendar.

## What measurement changed

### A 3 °C setback would have taken 16 hours to recover

Found by reading the 48-hour golden trace, not by any assertion about recovery. The morning comfort
window asked for 20 °C and the home reached **17.96 °C**.

The cause was defining "required heat" as the heat to *hold* the target, which assumes the home is
already at it. At -10 °C the compressor delivers 6.11 kW against a 6.0 kW holding load, so the
surplus available to close the gap was 0.14 °C/h against a 15-hour time constant - sixteen hours to
recover 3 °C, where real homes take one to three. Backup never engaged, because holding demand never
exceeded capacity.

This is what produced the droop second stage above. After the fix the same window recovers 17.5 →
19.1 °C in two hours, with backup cutting out once droop falls below threshold.

**The test that caught it was a physical sanity assertion placed before the golden comparison**, not
the comparison itself. A golden alone would have frozen the broken trajectory and passed forever.

### The analytical tests' detection power, and a vacuous row in one of them

Replacing the exact update with forward Euler fails **6 of the 7 analytical tests** and all three
1R1C property tests. The one survivor is the steady-state convergence test, and that is correct
rather than weak: Euler at 1-hour steps against a 15-hour time constant is stable and converges to
the *same* limit, so a test of the limit cannot distinguish integrators.

That probe also corrected a test of mine. The composition theory - `N` steps of `dt` must equal one
step of `N·dt`, which no approximate integrator satisfies - originally had two rows with `steps: 1`,
for "one hour at once" and "two hours at once". **The Euler probe passed both**, because with one
step the two sides are literally the same call and the row asserted nothing. Every row now has
`steps >= 2`, asserted in the test body, with large step sizes covered by taking few large pieces.

### The golden test was self-fulfilling until the output directory was wiped

`GoldenFile.PathFor` resolves against `AppContext.BaseDirectory`, so a stored golden has to be copied
next to the test assembly - and no project had ever done that, because no committed golden existed
before 1.3. The regeneration test wrote the file into the output directory and the comparison then
read it back **in the same run**, passing on a file it had just produced.

Fixed by committing the trace to `tests/Sim.Core.Tests/GoldenFiles/` with a `CopyToOutputDirectory`
rule, re-skipping the regeneration test, wiping `bin`/`obj` and confirming the comparison still
passes against the committed file alone. Probed afterwards: a 0.01 kW change in internal gains fails
it.

### Figures

| Gate | Before 1.3 | After 1.3 |
|---|---|---|
| `Sim.Core` line coverage | 91.45% | **93.39%** |
| `Sim.Core` branch coverage | 88.26% | **90.45%** |
| `Sim.Core` mutation score | 79.85% | **81.15%** (break 75) |
| Push-tier tests | 214 | **272** (1 skipped: the golden regenerator) |

Branch coverage first came in at **84.45%**, below the 85 gate, because the new validation and clamp
paths were untested - the same gap 1.2 found in `RegionPartition.Validate`, and the same argument
applies: a schedule validator whose rejections are untested is not known to reject anything, and
this one is what stops a heating and cooling band overlapping, which would surface as a home heating
and cooling alternately forever rather than as an error.

## What 1.3 does not do

**No home in a generated city has an archetype yet.** The models here are complete and tested, but
`City` and the city file carry topology and device nameplates only - `PLAN.md` 1.1 never asked for
thermal parameters - so the reference engine's steps 3 and 5 are still the stubs 0039 describes.

Wiring needs a per-home archetype index in the city model and the file format, which is a version
bump and a generator change. That is deliberately not bundled here: 1.4 needs the same per-home
device state for batteries, EVs and PV, and doing the state layout once for all device kinds is
better than doing it for HVAC alone and then reshaping it. Recorded as the next step rather than
left implicit.

## Enforcement

- `tests/Sim.Core.Tests/ThermalModelTests.cs` - the three analytical and two property tests for the
  1R1C update, with the Euler probe result recorded.
- `tests/Sim.Core.Tests/HvacTests.cs` - the deadband and backup unit tests and the three metamorphic
  tests.
- `tests/Sim.Core.Tests/ThermalEdgeCaseTests.cs` - every rejection and clamp path.
- `tests/Sim.Core.Tests/ThermalGoldenTests.cs` plus `GoldenFiles/thermal-home-48h.csv` - the 48-hour
  trace, with physical sanity asserted *before* the comparison so a regenerated golden cannot
  enshrine nonsense.
