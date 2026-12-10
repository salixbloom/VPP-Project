# 0024. CI tiers, trait filters and the exit-code-8 problem

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.2 specifies three tiers: push/PR, PR-only additions, and nightly. Implementing them
surfaced several behaviours that are not obvious and that silently produce false green.

## Decision

| Tier | Trigger | Content |
|---|---|---|
| Push | `push` on `main`, `develop`, `feature/**` | build, format, the push-tier test categories, coverage (**gated** since 0.7) |
| Integration | `pull_request` into `main`/`develop`, **and** pushes to `develop`/`main` | `docker-tests`, `benchmark-smoke` |
| Nightly | cron 09:00 UTC + dispatch | the full suite, unfiltered |

The push tier is expressed as **exclusions** of the non-push categories - `Integration`, `EndToEnd`,
`Validation`, `Performance` - per `PLAN.md`'s category table. An earlier version excluded only the
first two, which would have dragged `Validation` and `Performance` onto every push once they had
tests.

## Consequences

Behaviours encoded here because each one caused or nearly caused a false signal:

- **MTP exit code 8 = "zero tests ran".** Jobs targeting still-empty categories would fail, so
  `--ignore-exit-code 8` is applied **only** to those. It does **not** mask real failures - a failing
  test still exits 2 (verified). **Remove it once those categories have tests**, or it hides a real
  "no tests ran" regression.
- **`pull_request` workflows run from the BASE branch's workflow file.** Trigger changes are
  therefore self-blocking, and the symptom is *no checks at all* rather than a failing check.
- A same-repo PR fires **both** `push` and `pull_request`, so two runs appear. "4 passed / 2 skipped"
  is the expected shape, not a fault.
- The integration jobs also run on `develop`/`main` pushes as a safety net, because one early PR
  produced no `pull_request` run at all for reasons **never established**. Both paths are now
  verified green, but that unexplained gap is why the net exists - and it would matter if branch
  protection with **required status checks** were enabled, since those depend on the PR run existing.
- **Known gap in `PLAN.md`'s own tagging scheme:** its table splits `Equivalence` and `Statistical`
  into "every push (small)" and "nightly (large)", which `Category` alone cannot express. It needs a
  second trait such as `Size=Small|Large` that the plan does not define. Until then both run in the
  push tier.

## Enforcement

All four tiers observed green on real runners. `proto.yml` is written but **has never run** and
cannot until 0.4 adds a `.proto`; treat it as unproven.

## Correction (2026-12-09, PLAN.md 0.7)

The "coverage" in the push tier above **collected nothing from 0.2 until 0.7**. The step ran and
uploaded, but `ContinuousIntegrationBuild=true` rewrote the PDB source paths, so coverlet
instrumented zero modules and every report was empty. It went unnoticed for exactly the reason this
record should have anticipated: the step did not gate, and an empty report is indistinguishable from
a passing one when nothing checks it.

Fixed in 0.7 by building that job with `-p:DeterministicSourcePaths=false`, and coverage is now
gated per module. See [0037](0037-mutation-and-coverage-gates.md) for the diagnosis and the
thresholds.
