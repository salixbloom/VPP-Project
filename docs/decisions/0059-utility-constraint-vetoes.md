# 0059. Utility constraints: a real per-device gap closed, and an Oracle test that checks it

Status: Accepted
Date: 2026-12-19

## Context

`PLAN-phase2.md` 2.7 asks for two things: "no dispatch worsens a constrained circuit," and every
utility veto logged with its reason. 2.5 (decision 0057) already made a circuit's *pool* entirely
unpoolable while `GridConstraint` reports it constrained, and 2.6's `/dispatch/pool/{circuitId}`
refuses outright before trying any device. That looked like 2.7 might already be done as a side
effect - it is not: `POST /dispatch` (decision 0055's scripted driver) lets a caller name *any*
device directly, bypassing pools entirely, and nothing on that path had ever consulted a grid
constraint. A caller naming devices on a constrained circuit by hand would still be fully served.
That is the real gap this decision closes.

## Decision

**`CircuitConstraintTracker` moves from `Vpp.Pooling` to `Vpp.Fleet`.** Decision 0057 placed it in
`Vpp.Pooling` "since nothing else needs it" - that premise no longer holds, because
`Vpp.Dispatch`'s `EnrollmentValidator` now needs it too, and `Vpp.Dispatch` may not reference
`Vpp.Pooling` (no architectural reason to let dispatch depend on pooling). `Vpp.Fleet` is a
project both already depend on, so moving the tracker there - a Contracts-only type, exactly
within `Vpp.Fleet`'s existing bar - serves both without touching either project's dependency
rules.

**`EnrollmentValidator.Validate` gains an optional `circuitConstrained` parameter, checked
immediately after `UnknownDevice` and ahead of every enrollment-term check.** A utility
safety/reliability veto is unconditional - the enacted text's own carve-out permits it
regardless of `RulesProfile.UtilityMayBlockBeyondSafetyAndReliability`, which governs vetoes
*beyond* safety and reliability, not this one - so it outranks even a fully-enrolled, otherwise
compliant request. Defaulting the parameter to `false` means every one of the eighteen
pre-existing call sites in `EnrollmentValidatorTests` keeps its prior behaviour unchanged; only
`Dispatcher`'s own call site needed updating.

**`Dispatcher` gains an optional `CircuitConstraintTracker?` constructor parameter (default
`null`), resolves each device's circuit via the registry it already holds, and passes the result
into `EnrollmentValidator.Validate`.** Same backward-compatible shape: all sixteen pre-existing
`new Dispatcher(registry, fleet, history)` call sites across the test suite keep compiling and
keep their prior behaviour, while production wiring (`Vpp.Ingest`, DI) picks up the already-registered
`CircuitConstraintTracker` singleton automatically. A device whose circuit cannot be resolved is
not treated as constrained - the same "unrepresentable, not wrong" stance decision 0057 already
takes for the tracker itself.

**`DispatchTarget` (decision 0058) inherits this for free**, since it calls `Dispatch` per
allocated share internally - and keeps it as a second, independent safety net even though the
pool-level `IsPoolable` check in `Vpp.Ingest` already excludes a constrained circuit's pool before
`DispatchTarget` is ever invoked. Belt and suspenders, not redundant: if a circuit's constraint
state changes between reading the pool and executing the dispatch, the per-device check is what
actually prevents it from mattering.

**"Reduced/rerouted" is read as "reduced to zero" for this phase, not partial reduction or
cross-circuit rerouting.** The VPP has no way to compute a *safe* partial amount - no circuit
headroom in kW is representable at all (decision 0057) - so offering a smaller-but-nonzero
setpoint would be fabricating a number nothing backs. "Rerouting" to other circuits would need a
system-level target spanning multiple circuits/pools, which does not exist until a market
(Phase 3) or the closed loop (2.8) gives dispatch something to reroute *from*. Full refusal is the
conservative, honest reading available now.

**Every veto is logged, not just surfaced in the response.** `DispatchPublisherService` logs a
per-device utility veto for the `POST /dispatch` path (when an outcome's `Denial` is
`CircuitConstrained`); the same service exposes `LogPoolConstraintVeto` for the whole-pool refusal
`POST /dispatch/pool/{circuitId}` issues in `Program.cs` before trying any device at all - kept
there rather than duplicated as a second `[LoggerMessage]` partial class just for a top-level
endpoint lambda (CA1848 forbids calling `ILogger` extension methods directly; `Vpp.Dispatch`
itself stays logger-free, consistent with every other project in this phase's "pure function,
no infrastructure" bar).

**The `Oracle` test compares VPP belief against sim truth, not a hand-built flag against itself.**
`UtilityConstraintOracleTests` constructs a real `Sim.Grid.GridMonitor` with real `GridRatings`,
feeds it a genuinely overloaded circuit, and converts the resulting `GridTransition` through
`CityRun.CreateConstraint` (then `RatedGridRun`) - the exact function the real publisher uses - before handing it
to `CircuitConstraintTracker` and proving `Dispatcher` refuses. A companion case does the same
for a circuit within its rating, proving the tracker does not block legitimate dispatch when sim
truth says there is no overload. No Docker or broker involved: a synthetic correspondence check
tagged only `Oracle`, not `Integration`, so it runs in the Docker-free CI job - reached from
`Integration.Tests` only because that project already has `InternalsVisibleTo` access to
`Sim.Host`'s internal `CityRun`.

## Consequences

- `tests/Vpp.Fleet.Tests/CircuitConstraintTrackerTests.cs` replaces the file that lived in
  `tests/Vpp.Pooling.Tests`, following the type's move.
- A future phase that gives dispatch an actual system-level target to reroute shortfalls across
  circuits (Phase 3's market, or 2.8's closed loop) is the natural place to revisit "reduced to
  zero" in favor of a real partial/rerouted figure - this decision's refusal-only reading is a
  floor, not a ceiling.
