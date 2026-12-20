# 0063. SpokaneToday: a load-threshold program, kept out of the MarketProduct taxonomy

Status: Accepted
Date: 2026-12-20

## Context

`PLAN-phase2.md` 3.3 asks for the `SpokaneToday` profile's own demand-response program: the
utility calls peak events ("the same stress flag, or its own load threshold"), pays customers a
flat $/kWh for energy delivered during them, and the profile has no wholesale market access at
all. The last of those three was already true before this decision - `RulesProfile.SpokaneToday`
has set `WholesaleMarketAccess = false` since decision 0056 - so this sub-phase's real work is the
other two: detecting an event, and paying for one.

## Decision

**A load threshold, not `Vpp.Market.StressCalendar`'s stress flag.** `StressCalendar` ranks the
top-N highest-priced intervals of a market price series; `SpokaneToday` has no price series to
rank, because it has no market access at all (the same fact this decision's whole premise rests
on). A threshold against circuit loading - the `GridConstraint.LoadingFraction` this solution
already carries from decision 0057 - needs no series and matches what a real utility
load-management program actually triggers on.

**`PeakEventDetector` is a small stateful class, not a pure function, because a peak event is a
span, not a sample.** It takes loading-fraction samples in time order and reports closed
`PeakEvent(start, end)` spans - opened the instant a sample meets or exceeds the threshold, closed
the instant a later sample drops back below it. An event still open when sampling stops is never
reported, by design: a span with no end is not yet a fact to settle against.

**`SpokaneTodayProgram.Pay` is a one-line multiplication, deliberately not reaching into
`DeliveryMeasurement` itself.** It takes a delivered-kWh number directly rather than the baseline
and event intervals, so the payment formula ("delivered energy × rate, exactly") stays provably
exact and independent of how delivery was measured - callers compose it with
`DeliveryMeasurement.MeasuredDeliveryKwh` (3.2) themselves.

**`UtilityEventPayment` is its own type, not a `SettlementStatement` with some `MarketProduct`
value pressed into service.** `SettlementStatement.Product` is a `Contracts.V1.MarketProduct` -
one of the four wholesale products this profile explicitly has none of access to. Forcing this
payment into that taxonomy (even as a new enum value) would say, structurally, that a
`SpokaneToday` payment is a flavor of wholesale settlement - exactly backwards from what "no
wholesale market access in this profile" means. A parallel, smaller record keeps that distinction
visible in the type system rather than only in a comment.

**The `Architecture.Tests` rule enforcing "`Sim.*` never sees `Vpp.*`" is now exhaustive over
every `Vpp.*` project**, not the four that existed when it was first written. PLAN 3.3's third
test - "switching profiles on the same seed changes only the market layer; sim physics up to the
first dispatch is identical" - is actually a claim about this rule: if `Sim.Core`/`Sim.Grid`/
`Sim.Weather`/`Sim.CityBuilder`/`Sim.Host` cannot reference `Vpp.Rules` (the profile type itself)
even transitively, then no simulated physics can possibly depend on which profile is active,
full stop. Before this decision the rule's forbidden list had fallen behind - it named
`Vpp.Ingest`/`Vpp.Fleet`/`Vpp.Dispatch` but not `Vpp.Rules`, `Vpp.Eligibility`, `Vpp.Pooling`, or
the two new projects from 3.1/3.2 - so the guarantee 3.3 needed was true by accident, not by an
enforced rule. It now names every `Vpp.*` project explicitly.

**What demonstrates the other half of that claim - that the two profiles are not merely
*architecturally incapable* of affecting physics but also *actually* diverge somewhere - is a new
`Vpp.Eligibility.Tests` test, not a full two-profile simulation run.** `ProfileIsolationTests`
feeds the identical `DeviceRegistry`/`FleetState` *instances* (not merely equal values) into
`EligibilityEngine.Evaluate` under both profiles: `SpokaneToday` denies wholesale eligibility
outright (`NoWholesaleMarketAccess`), `RtoBaaja2108` grants it for the same device and reading.
Running the whole simulation twice under each profile to diff its physics was considered and
rejected as disproportionate: the architecture rule above already makes that outcome a certainty,
not merely probable, so a runtime test proving it again would be re-testing the architecture
rule rather than testing anything `Vpp.Eligibility` itself does.

## Consequences

- `PeakEventDetector` has no connection yet to a live `GridConstraint` stream - something will
  need to feed it real loading-fraction samples (from `CircuitConstraintTracker` or a new
  subscriber) once `SpokaneToday` runs against a live circuit. That wiring, like 3.2's `MarketCall`
  wiring, is a `Market.Sim`-host-level concern for a later increment, not this sub-phase's.
- A future profile with its own non-wholesale program (if one is ever added) has a direct
  precedent to follow: its own small record type, not a shoehorned `MarketProduct` tag.
