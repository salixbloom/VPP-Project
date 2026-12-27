# 0100. Keep only running code in `src`, and define shared settlement names once

- **Status:** Accepted
- **Date:** 2026-12-27
- **Amends:** [0056](0056-eligibility-engine.md), [0057](0057-pooling-engine.md), [0068](0068-closed-loop-orchestrator.md)

## Context

- `Vpp.ClosedLoop` was written to be called by a live market host. `Market.Sim` was then built without
  it, so only tests called it. It also shares revenue after the penalty, while the live settlement
  charges the whole penalty to the VPP. Read as production code, it describes a policy nobody runs.
- `Vpp.Eligibility` was two files, used by `Vpp.Pooling` and by the host that also uses pooling.
- `Vpp.Ingest` and `Market.Sim` each declared the call product names and the records passed between
  them over HTTP. A field renamed on one side would have arrived empty with no error.
- The dependency tests listed forbidden projects by hand, and several lists had gaps.

## Decision

- The closed-loop orchestrator lives in `Vpp.ClosedLoop.Tests`, as a harness that runs the engines end
  to end. It is not evidence for how live payouts are split; the settlement tests are.
- Eligibility is a folder of `Vpp.Pooling` and keeps the namespace `Vpp.Eligibility`.
- `Vpp.Settlement` owns the product names and the records of the settlement and market candidate feeds. Both hosts already
  reference it. They stay out of `Contracts`, which holds device messages.
- One table in `DependencyRuleTests` lists what each project may reference, and must match exactly.

## Consequences

- A new project, or a new reference, needs a row in that table in the same change.
- `Vpp.Settlement` now holds a wire format between two services. They ship together, so a field can be
  renamed in one change.

## Enforcement

`DependencyRuleTests` checks both the project files and the compiled assemblies.
