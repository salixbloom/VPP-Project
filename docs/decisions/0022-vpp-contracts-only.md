# 0022. `Vpp.*` may reference only `Contracts`

- **Status:** Accepted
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
- **Unresolved consequence for `PLAN.md` 0.6**, which wants `ServiceDefaults` to supply OpenTelemetry,
  health checks and shared config to the services - and `Vpp.Ingest` is one of them. Under literal
  enforcement it cannot reference it. 0.6 must either configure OTel and health inside `Vpp.Ingest`
  itself, or amend this record. **Do not quietly re-add the reference** - the rule will fail, and
  that is intended.
- `PLAN.md`'s sentence names only `Vpp.*`, so `Market.Sim` and `Dashboard` keep their
  `ServiceDefaults` references.

## Enforcement

`Architecture.Tests.DependencyRuleTests.Vpp_talks_only_through_contracts`, negative-tested:
re-adding the `ServiceDefaults` reference fails the rule naming the offending type.
