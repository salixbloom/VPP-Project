# 0065. Rule-based bidding: price-taker at $0, nameplate-or-nothing per hour

Status: Accepted
Date: 2026-12-20

## Context

`PLAN-phase2.md` 3.5 asks for rule-based bidders for all three biddable products: capacity
(commit the season's P90, minus a safety margin), reserves (offer remaining P90 headroom),
energy (charge cheap hours, discharge expensive hours, within state-of-charge, comfort and
EV-deadline limits) - explicitly sanctioning "upgrade to an OR-Tools optimizer only if studies
show the rules leave meaningful money on the table," i.e. a simple heuristic is the correct level
of sophistication to build now, not a placeholder for one.

## Decision

**Every bid prices at $0.00 - a price-taker, not a reservation price.** The VPP has no marginal
cost to stand by (capacity, reserves) or to discharge a battery with no fuel cost (energy), so
any nonnegative clearing price is worth accepting; bidding higher would only risk rejection for
no benefit, and nothing in this solution has data to justify a higher reservation price anyway.
This also makes two of 3.5's own monotonicity tests trivially and correctly true: a bid quantity
that never depends on price or penalty in the first place can never be *reduced* by a higher
price or *increased* by a higher penalty.

**A constrained circuit produces no bid at all - `null`, or an empty plan - not a zero-quantity
bid.** The same "reduced to zero" stance decision 0059 already took for dispatch, extended to
bidding: there is nothing to offer, which is a different claim than offering nothing.

**Energy bidding selects whole hours at full nameplate rate, never a partial amount per hour.**
How many hours get selected is what state-of-charge limits (`floor(availableEnergyKwh /
nameplateKw)` hours of discharge, `floor(headroomKwh / nameplateKw)` hours of charge from
whatever remains), not how much per hour. This was chosen specifically to make "higher prices
never reduce the quantity offered" provable rather than merely plausible: raising one hour's
price while holding every other hour fixed can only move its rank up, never down, so it can only
move from "outside the budgeted top set" to "inside" (0 to nameplate) and never the reverse. A
running, order-dependent greedy allocation (discharge the most expensive hours first, charging
whatever remains, tracking state of charge hour by hour) was considered and rejected: it is more
physically realistic but makes that same monotonicity property materially harder to state and
prove, for a sub-phase PLAN itself asks to keep simple.

**Discharge becomes a `Bid` (day-ahead energy); charge becomes a plain `ChargeHour`, not a
`Bid`.** Decision 0062's `MarketClearing.Clear` (3.2) only ever awards a *supply* bid - "accepted
if bid price ≤ clearing price" is PLAN's own literal description of day-ahead energy, and it only
describes one side. There is no wholesale buy-side mechanism in this solution to bid a purchase
into, so charging is scheduled as an internal operational decision against whatever retail rate
applies - stated here rather than silently assumed, the same honesty this project has applied to
every other representability boundary.

**Comfort bands and EV deadlines are not enforced, and that is a finding carried forward from
decision 0055, not a new gap.** `Contracts.V1.DeviceInfo` has never carried comfort-band or
EV-deadline fields - decision 0055 already established this for `Vpp.Dispatch.EnrollmentValidator`
("comfort band and EV deadline are NOT enforced, because `DeviceInfo` carries no such fields at
all, stated rather than hidden"), and the same absence applies here for the identical reason:
there is nothing in the wire schema for a bidder to read. The 3.5 property test exercises what
*is* representable - nameplate rate, state-of-charge-derived energy budgets, and circuit headroom
- checked against bounds computed independently of each bidder's own formula (a nameplate
ceiling, an energy-budget ceiling, the constrained-circuit flag), not by re-deriving the bidder's
arithmetic and comparing it to itself.

**`Vpp.Bidding` references only `Contracts`.** It constructs `Bid` messages directly - the same
precedent `Vpp.Dispatch` set for `DispatchCommand` - but needs no price lookup (everything prices
at $0.00) and no live pool or fleet state: every number it needs is a plain parameter the caller
already has from 2.x's and 3.1-3.4's own engines. This is the narrowest bar any `Vpp.*` project
has needed yet, narrower even than `Vpp.Market`'s (which at least needed nothing from `Contracts`
either, but for a different reason: pricing has no messages at all, while bidding's *output* is
one).

## Consequences

- None of `CapacityBidder`, `ReservesBidder`, or `EnergyBidder` is wired to a live `Pool`,
  `AvailabilityForecaster` result, `EventHistory`, or `IPriceEngine` yet - the same deferred-wiring
  status every prior Phase 3 sub-phase has left for its own engine. A `Market.Sim` host (or 3.7's
  "full loop") is where `Vpp.Forecast`'s P90, `Vpp.Market`'s clearing prices, and
  `Vpp.Dispatch`/`Vpp.Pooling`'s live state actually become these bidders' parameters.
- If a future phase adds comfort-band or EV-deadline fields to `registry.proto` (the same kind of
  schema change that would also unblock `Vpp.Dispatch`'s own gap), `Vpp.Bidding`'s energy plan is
  the natural place to add a third selection constraint alongside nameplate rate and energy
  budget - the hour-selection structure does not need to change, only what bounds `dischargeCount`.
- A reservation price above $0.00 (bidding to extract more than the minimum, when the VPP believes
  it has market power or a real marginal cost) is the natural next increment if a study ever shows
  the $0.00 price-taker rule leaves money on the table - exactly the condition PLAN's own "upgrade
  only if studies show..." already names.
