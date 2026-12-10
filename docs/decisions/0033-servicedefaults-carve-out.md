# 0033. `Vpp.*` may also reference `ServiceDefaults` (supersedes 0022)

- **Status:** Accepted
- **Date:** 2026-12-09
- **Supersedes:** [0022](0022-vpp-contracts-only.md)

## Context

[0022](0022-vpp-contracts-only.md) read `PLAN.md` 0.1 literally - "`Vpp.*` never references `Sim.*`;
it only talks through `Contracts`" - and forbade `Vpp.Ingest` from referencing anything but
`Contracts`. It recorded the cost it was accepting:

> the OTel exporter wiring, resource attributes and health-check endpoints will exist **twice** -
> once in `ServiceDefaults` for `Sim.Host`/`Market.Sim`/`Dashboard`, once inside `Vpp.Ingest`.
> Those copies can drift.

0022 also recorded what would justify revisiting it, and `PLAN.md` 0.6 is where the cost comes due:
0.6 asks for `ServiceDefaults` to supply OpenTelemetry, health checks and shared configuration to
the services, and `Vpp.Ingest` is one of them.

## Decision

**`Vpp.Ingest` may reference `ServiceDefaults`.** Every other project in the solution stays
forbidden to it.

The reasoning is the one 0022 itself set out: the rule's *purpose* is to keep the VPP side blind to
the simulation, so that it is a plausible stand-in for software talking to real devices.
`ServiceDefaults` contains no simulation types and no knowledge of the model - it is OpenTelemetry
wiring, health checks and logging configuration, the kind of thing a real VPP operator's services
would also share. Referencing it tells `Vpp.Ingest` nothing about how the city is simulated.

The owner was asked and chose this supersession over the duplication.

## The carve-out needs a second rule to be safe

Permitting the reference opens a transitive hole that 0022 did not have: if `ServiceDefaults` ever
referenced `Sim.Core`, then `Vpp.Ingest` would depend on the simulation through it, and the
dependency test would still pass. The carve-out is only as good as `ServiceDefaults` staying
infrastructure.

So this record adds an obligation, not just a permission: **`ServiceDefaults` must depend on nothing
else in the solution**, enforced the same way `Contracts` is. Without that test, this record
converts a hard guarantee into an honour system.

## Consequences

- Telemetry configuration exists once. `Sim.Host` and `Vpp.Ingest` call the same
  `AddServiceDefaults`, so their traces and metrics cannot disagree about resource attributes or
  exporter wiring - which is what makes a single publish-to-receive trace in 0.6 possible at all.
- `ServiceDefaults` is now load-bearing for the architecture, not merely convenient. Adding a
  project reference to it is a decision, not a tidy-up.
- The literal reading of `PLAN.md` 0.1 is no longer enforced as written. The enforced rule is now
  "`Contracts` plus cross-cutting infrastructure", and `PLAN.md` 0.1's wording and this record
  disagree on their face. That is deliberate and recorded here rather than silently absorbed.
- If `ServiceDefaults` ever needs to know something about the simulation, this record must be
  revisited before that reference is added - the fix is a new project, not a widened exception.

## Enforcement

`tests/Architecture.Tests/DependencyRuleTests.cs`:

- `Vpp_talks_only_through_contracts_and_shared_infrastructure` - `Vpp.Ingest` may reference
  `Contracts` and `ServiceDefaults`, nothing else in the solution.
- `ServiceDefaults_depends_on_nothing_else_in_the_solution` - closes the transitive hole above.

Both rules run over `AssemblyMarker` types, because NetArchTest reports a rule over zero types as a
pass ([0021](0021-assembly-markers.md)).
