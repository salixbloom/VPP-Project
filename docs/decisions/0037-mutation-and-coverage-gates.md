# 0037. Mutation and coverage gates: measured thresholds, per-module scoping, MTP runner

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.7 asks for "Stryker.NET config for `Sim.Core` and `Sim.Grid`" and "coverage thresholds
configured". Both are gates, and a gate is only worth having if it fails when it should. Setting
either number by taste would have produced one of the two useless outcomes: a threshold so low
nothing trips it, or one so high the build is permanently red and routinely overridden.

So both were **measured first**, and the measuring turned up four things that changed the design.

## Decision

### 1. Stryker must use the MTP test runner, not VSTest

Stryker's default runner is VSTest. This repo runs **xunit.v3 on Microsoft.Testing.Platform** and
references no `Microsoft.NET.Test.Sdk`, so VSTest discovers **zero** tests:

```
Could not find testhost for test source ...Sim.Core.Tests.dll
Verify that: - The test project references the 'Microsoft.NET.Test.Sdk' NuGet package.
```

That is the same VSTest/MTP incompatibility that forced the test-platform choice in 0.2. The fix is
`--test-runner mtp`. Note the valid values are `vstest` and `mtp` only - `dotnettest` is **not** one
of them, and passing it is accepted silently and then ignored, which cost a wasted run.

Stryker also reads `stryker-config.json` from the **current directory**, and each project is mutated
from its own directory, so `--config-file` must be passed explicitly or the thresholds silently do
not apply.

### 2. The mutation threshold is 70%, measured not aspirational

`Sim.Core`, measured 2026-12-09: **119 killed, 36 survived, 8 no-coverage, 65 ignored - score
73.01%**. Of the 65 ignored, only 11 come from this config (8 by `ignore-mutations`, 3 by
`ignore-methods` - verified against the report's own `statusReason` rather than assumed); the other
54 are Stryker's built-in "block already covered" filter. `break` is set to **70**, just below, so the gate is real and passes today. `low` 75 and
`high` 85 are reporting bands, not gates.

These are a **ratchet**. Raise them as the score rises; lowering one to turn a red build green needs
a recorded reason, or the gate becomes decoration.

### 3. `Sim.Grid` is configured but cannot run yet

**Update 2026-12-12:** [Phase 1.9](0046-rated-grid-loading.md) supersedes this section.
`Sim.Grid` runs under both gates with a 75% mutation floor and 85% line and branch coverage floors.

`PLAN.md` names it, so the config covers it. But `Sim.Grid` contains nothing except
`AssemblyMarker`, `Sim.Grid.Tests` contains no tests, and Stryker exits 1 with **"No test detected
for project"**. Running it nightly would fail every night for a reason unrelated to the code.

`scripts/mutation.sh` therefore skips it **loudly**, and - this is the part that matters - **fails
if a skipped project has quietly gained tests**, so the skip cannot outlive its justification.

`PLAN.md` 0.7's Stryker line is marked **partial**, not done, for this reason: half of what it names
cannot run. It was initially ticked complete with a parenthetical caveat, which treated this
differently from the `Tests.Shared` line immediately above it despite both being half-built. The
inconsistency was the tell - two similar situations marked two different ways invites the reader to
assume this half was finished.

### 4. Coverage must be scoped per module, with generated code excluded

Two measurements forced this:

| Measurement | Unscoped | Scoped / excluded |
|---|---|---|
| `Sim.Core.Tests` run total | 20.43% | **92.85%** (`Sim.Core` only) |
| `Contracts` line coverage | 67.05% | **97.67%** (generated protobuf excluded) |

coverlet instruments every assembly a test run loads, so a run of `Sim.Core.Tests` reports
`Contracts` and `Tests.Shared` at 0% simply because it never touches them - a global threshold would
have measured mostly absence. And the `Contracts` gap is Google's generated serializers, which
nobody should test; worse, that figure would **decay as the schema grows**, so a threshold set
against it would eventually fail for reasons unrelated to test quality.

Enforced thresholds. **One value per module, checked against both line and branch coverage**, so it
must sit below the lower of the two:

| Module | Measured (line / branch) | Gate (line **and** branch) |
|---|---|---|
| `Sim.Core` | 92.85% / 89.53% | **85%** |
| `Contracts` | 97.67% / 100% | **92%** |
| `Tests.Shared` | 77.84% / 80% | **72%** |

Branch, not just line, because line coverage counts an untested `else` as covered whenever the `if`
ran - gating lines alone would have been the weaker choice. coverlet's `--threshold` accepts only a
single value (passing two fails with "expects a single argument"), and each `--threshold-type` given
is checked against it, which is why there is one number rather than two.

The first draft of `scripts/coverage.sh` carried a separate branch column that was parsed and then
never passed to coverlet - a gate that read as enforced and enforced nothing. It was caught by
re-reading the script rather than by any test, which is worth noting: a gate's own correctness has
no gate.

### 5. Some modules are measured but deliberately not gated

`Sim.Host` (13.19%) and `Vpp.Ingest` (21.91%) are **not** untested. Their behaviour is covered by
the Integration and EndToEnd suites, which run each service as a **separate process** that
in-process instrumentation cannot observe. A threshold here would punish tested code by a mechanism
incapable of seeing the tests. `ServiceDefaults` is the same case. Cross-process coverage is out of
scope for Phase 0.

This is the honest reading of a low number, and it is also the easy thing to get wrong in the other
direction: if those services later grow logic that *should* have unit tests, the absence of a gate
will not say so. That is a known limitation, not a solved problem.

### 6. CI coverage had been measuring nothing since 0.2, and the gate is what found it

The gate's first gated CI run failed - every module reported **0%**:

```
Skipping module 'Sim.Core.dll': not eligible for instrumentation.
Module has no local source documents matching heuristic 'MissingAll' (portable PDB).
No modules were instrumented. Selected: 1, Instrumented: 0
```

Cause: `Directory.Build.props` sets `ContinuousIntegrationBuild=true` when `CI=true`, which enables
deterministic source paths and rewrites the source document paths inside every PDB. coverlet cannot
then resolve a single source file, so it skips every module and reports zero.

**This was happening from 0.2 onward and nobody could have noticed**, because the old step measured
and uploaded without gating: an empty report is indistinguishable from a passing one when nothing
checks it. The uploaded Cobertura files were 2.4 KB for eight projects. Every statement anyone made
about "CI collects coverage" was true only in the sense that the command ran.

Reproduced locally by building with `CI=true` (zero instrumentation) and fixed by building the
coverage job with `-p:DeterministicSourcePaths=false` (92.85% returns). `Deterministic=true` is
untouched - only source-path rewriting is disabled, and only in the job that builds purely to run
tests and measure coverage.

Two lessons worth keeping, both about gates rather than coverage:

- An ungated measurement decays silently. This one was broken for weeks while looking healthy.
- `scripts/coverage.sh` now distinguishes **"instrumented nothing"** from **"below threshold"**.
  Zero instrumentation trips any threshold, so the first failure reported itself as a coverage
  regression when the measurement was simply broken - and the script's own summary compounded it by
  saying "every threshold was skipped" when in fact every threshold had run and failed. Both
  messages are fixed.

## Consequences

- CI's coverage step **gates** where it previously only measured and uploaded. coverlet exits 2 on a
  violation (verified by probe), which is a real gate - unlike the target's own exit code, which
  coverlet does not propagate (recorded in 0024).
- `nightly.yml` has **no `if: false` jobs left**. Mutation testing and the full benchmark run are
  both live.
- Both gates were verified by **probe** rather than assumed: a coverage threshold of 91 on
  `Sim.Core` exits 1 with "The total **branch** coverage is below the specified 91" - note that 91
  is above its branch figure but below its line figure, so this confirms the branch half is live -
  and a `break` of 95 fails the mutation script. A gate nobody has watched fail is not known to be a
  gate.
- Logic lives in `scripts/coverage.sh` and `scripts/mutation.sh`, not inline in YAML, so a red gate
  can be reproduced locally. These are bash, which on Windows means Git Bash; that is already a
  dependency of this workflow.

## A finding worth keeping: mutation testing found redundant code, not a test gap

Several survivors in `SimTimer.Reschedule` are **equivalent mutants**, and tracing why is
informative. The code is:

```csharp
long next = _dueAtSeconds + _periodSeconds;
if (next <= nowSeconds)
{
    long missed = (nowSeconds - _dueAtSeconds) / _periodSeconds;
    next = _dueAtSeconds + ((missed + 1) * _periodSeconds);
}
```

When `nowSeconds < _dueAtSeconds + _periodSeconds`, integer division makes `missed` zero and the
catch-up branch recomputes **exactly** `_dueAtSeconds + _periodSeconds` - the value the first line
already held. The branch is self-correcting, so mutating that first line changes nothing observable,
and no test can kill it.

The conclusion is about the code, not the tests: **the first assignment and the branch are
redundant**, and the whole method reduces to the catch-up expression alone (valid because
`Reschedule` is only called after firing, so `nowSeconds >= _dueAtSeconds`). That simplification is
**not** being made here - it is `Sim.Core` code from 0.5 and out of 0.7's scope - but it is recorded
so the next person does not mistake these survivors for missing tests, and so the simplification is
not lost. The `Units.cs` survivors at the zero boundary are equivalent for the same reason:
`netKw > 0 ? netKw : 0` and `netKw >= 0 ? netKw : 0` agree at zero.

`NoCoverage: 8` is a different matter and *is* a genuine gap worth closing when `Sim.Core` is next
touched.

## Correction (2026-12-10, after PLAN.md 1.1)

The first real nightly run of this gate **failed**, and for the same reason the coverage gate had
failed one day earlier: **a module was attributed to one test project.** Stryker mutates a module and
runs only the test projects it is given, so `Sim.Core` - listed with `Sim.Core.Tests` alone - scored
against a third of its tests once 1.1 added the city model, which is tested from
`Sim.CityBuilder.Tests` and `Tests.Shared.Tests`. Every mutant those projects would have killed
counted as survived.

| Test projects named | Score |
|---|---|
| `Sim.Core.Tests` only, before 1.1 | 73.01% |
| `Sim.Core.Tests` only, after 1.1 | below 70 - **nightly failed** |
| All three, after 1.1 | **78.76%** (203 killed / 43 survived) |

The code was not under-tested; the measurement was partial. `scripts/mutation.sh` now takes a list of
test projects per module and passes one `--test-project` flag each. `break` is ratcheted 70 -> 75
against the measured 78.76%.

**The failure message was itself wrong**, and that is the more useful lesson. The script printed
*"ERROR: no project was mutated, so this run enforced nothing"* when Stryker had in fact run,
produced a 144 KB report and reported a score below the threshold - because `ran` only incremented
on success, so "all attempts failed" was indistinguishable from "nothing ran". The identical
conflation was found and fixed in `scripts/coverage.sh` the day before; it was not carried across to
this script. **Fixing a bug in one of two sibling scripts is not fixing the bug.**

## Enforcement

- `scripts/coverage.sh` - per-module thresholds, run by `ci.yml` on every push and PR. Fails if no
  module was gated, so a configuration slip cannot turn the gate into a no-op.
- `scripts/mutation.sh` - Stryker for `Sim.Core` across all three test projects that exercise it,
  run by `nightly.yml`. Distinguishes "nothing attempted" from "all attempts failed", and fails if a
  skipped project has gained tests.

**Update 2026-12-27:** `SimTimer` is gone ([0099](0099-no-simulation-clock.md)); the finding about redundant code still stands.
