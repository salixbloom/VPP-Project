# 0068. The full loop as a pure orchestrator, not a live Market.Sim host

Status: Accepted. Now a test harness in `Vpp.ClosedLoop.Tests` ([0100](0100-projects-hold-what-runs.md))
Date: 2026-12-20

## Context

`PLAN-phase2.md` 3.7 asks for the full loop - "sim to VPP (forecast to bids) to market to awards
to dispatch to sim to meter data to settlement," running under both profiles - with `ClosedLoop`,
`Oracle` and `Chaos` tests. Taken literally end to end, this is a live, multi-process integration
spanning a real `Market.Sim` host with MQTT/HTTP wiring, `AppHost` orchestration, and a real
dispatch round trip through 2.6-2.8's already-built `DispatchPublisherService`/`ClosedLoopDriver`.

## Decision

**3.7 is built as `Vpp.ClosedLoop`, a pure, synchronous orchestrator chaining every Phase 3
engine - not a live host.** Every prior Phase 3 sub-phase (3.1-3.6) built its own engine pure and
left live-host wiring explicitly deferred; 3.7 is where that debt would come due if taken
literally, and doing so for real means building a `Market.Sim` host roughly comparable in scope
to everything 2.1-2.8 built for `Vpp.Ingest` combined. `ClosedLoopOrchestrator.Run` chains 3.4's
forecast, 3.5's bidders, 3.2's clearing, 3.2/3.6's settlement, and 3.6's ledger entries in one
call, under both profiles, which is what the plan's own test list actually exercises
(`ClosedLoop`/`Oracle`/`Chaos`) - none of those three tests need a live process to be meaningful.
"Dispatch to sim" - actually delivering an awarded target to a device - is not reattempted here:
it is already built (`DispatchPublisherService.DispatchToPoolAsync`, `ClosedLoopDriver`, decision
0060), and wiring an award into that surface is a live-host concern the same way 3.2's `MarketCall`
and 3.5's bidder inputs already are.

**`Vpp.ClosedLoop` named instead of `Vpp.Loop`.** `Vpp.Loop`'s own namespace triggered CA1716
("Loop" is a reserved keyword in other .NET languages this analyzer checks for) - found by
building, not by anticipating it, and fixed by renaming rather than suppressing.

**Energy bidding runs before capacity, and capacity's own bid is capped by whatever energy
bidding leaves behind.** A battery that commits more of its state of charge to energy arbitrage
has objectively less left to stand behind a same-day capacity call - `sustainableKw =
remainingEnergyKwh / capacityEventDurationHours`, and `effectiveCapacityP90Kw =
min(forecastP90Kw, sustainableKw)`. This is a real, defensible sequencing choice on its own
terms; decision 0067 found it does *not* make capacity react to Mid-C's price level (energy's own
hour-count selection is price-rank-invariant, not price-level-sensitive), which is a property of
decision 0065's deliberately price-independent bidders, not a flaw in this sequencing.

**`SpokaneToday` runs an entirely different pipeline, not an early return.** `RunSpokaneToday`
exercises decision 0063's own load-threshold peak-event detector and flat-rate payment - no bid,
no award, no wholesale settlement at all, since the profile has none. This is what makes "runs
under both profiles" (3.7's own test) a real comparison of two materially different code paths,
not a trivial check that one of them does nothing.

**The `Oracle` tests use real `Sim.Core.Devices.Battery` physics, not a hand-typed "measured"
number.** `Battery.Step` under `BatteryMode.VppDispatch`, given a command exceeding the battery's
own nameplate or available energy, produces the real, physics-clamped delivery - decision 0059's
and 2.7's `UtilityConstraintOracleTests` established the convention (compare VPP belief against
real sim-truth objects, not a flag built by hand) for `Sim.Grid.GridMonitor`; this is the same
convention applied to `Sim.Core.Devices.Battery`, confirming settlement revenue and penalty tie
out exactly to whatever that real physics actually produced.

**`Vpp.ClosedLoop` references `Contracts`, `Vpp.Rules`, and every pure Phase 3 engine it chains -
and nothing else.** No `Vpp.Fleet`/`Vpp.Dispatch`/`Vpp.Eligibility`/`Vpp.Pooling`, no
infrastructure, no `Market.Sim`: it returns `LedgerEntry` records rather than writing them
anywhere, so persisting them through a real `ISettlementLedger` is the caller's job, and it takes
live fleet/pool state as plain parameters rather than reaching into the projects that track it.

## Consequences

- A real `Market.Sim` host that actually runs this orchestrator against live MQTT/HTTP data - the
  literal remaining half of 3.7's own description - is a distinct, larger increment this decision
  deliberately did not attempt. `ClosedLoopOrchestrator.Run`'s plain-parameter shape is what makes
  that increment additive rather than a rewrite: a host supplies real data to the same function
  signature, it does not change the function.
- The forecast granularity mismatch `LoopInputs` documents (3.4 is hourly, 3.5's capacity bid is
  seasonal; this orchestrator reuses one hourly forecast call as a simplification for both) is
  inherited from those two sub-phases' own scoping, not introduced here, and is the natural place
  for either of them to revisit if a real seasonal forecast is ever built.
