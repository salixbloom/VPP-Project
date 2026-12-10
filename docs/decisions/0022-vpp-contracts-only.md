# 0022. `Vpp.*` may reference only `Contracts`

> **Superseded by [0033](0033-servicedefaults-carve-out.md).** `Vpp.Ingest` may now also
> reference `ServiceDefaults`. The duplication this record chose to accept came due at
> `PLAN.md` 0.6, and the owner chose the carve-out over it. Everything below stands as the
> reasoning at the time.

- **Status:** Superseded by [0033](0033-servicedefaults-carve-out.md)
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.1 states: "`Vpp.*` never references `Sim.*`; it only talks through `Contracts`." That
admits two readings. The looser one - forbid only `Sim.*` - would have allowed `Vpp.Ingest` to
reference `ServiceDefaults`, which is shared OpenTelemetry and health-check plumbing. The owner
chose to enforce the sentence literally.

## Decision

`Contracts` is the **only** in-solution assembly `Vpp.*` may depend on. The rule
`Vpp_talks_only_through_contracts` forbids `Sim.Core`, `Sim.Grid`, `Sim.Weather`, `Sim.CityBuilder`,
`Sim.Host`, `Market.Sim`, `Dashboard` **and `ServiceDefaults`**.

## Consequences

- The VPP side cannot accidentally reach into simulation internals: it sees messages only, which is
  what makes it a plausible stand-in for software talking to real devices.
- **Consequence for `PLAN.md` 0.6, now settled.** 0.6 wants `ServiceDefaults` to supply
  OpenTelemetry, health checks and shared config to the services, and `Vpp.Ingest` is one of them.
  Under literal enforcement it cannot reference it.
  **Resolution: `Vpp.Ingest` configures its own OpenTelemetry and health checks.** This rule stands
  unchanged, because relaxing it would reverse an explicit owner decision ("enforce `PLAN.md`
  literally") rather than settle it.
  The cost is real and should be stated rather than discovered: the OTel exporter wiring, resource
  attributes and health-check endpoints will exist **twice** - once in `ServiceDefaults` for
  `Sim.Host`/`Market.Sim`/`Dashboard`, once inside `Vpp.Ingest`. Those copies can drift.
  **Superseding this record remains available** if that duplication proves worse than the coupling
  it avoids: the argument for a carve-out is that `ServiceDefaults` is cross-cutting infrastructure
  rather than simulation internals, so the *spirit* of "only talks through `Contracts`" - keep the
  VPP side blind to the simulation - would survive it. That case was put to the owner once and
  literal enforcement was chosen; it is not being re-litigated unilaterally.
  **Do not quietly re-add the reference** - the rule will fail, and that is intended.
- `PLAN.md`'s sentence names only `Vpp.*`, so `Market.Sim` and `Dashboard` keep their
  `ServiceDefaults` references.

## Enforcement

`Architecture.Tests.DependencyRuleTests.Vpp_talks_only_through_contracts`, negative-tested:
re-adding the `ServiceDefaults` reference fails the rule naming the offending type.
