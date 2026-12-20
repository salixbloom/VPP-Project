# 0062. Market clearing and settlement: money as decimal text, awards never partial

Status: Accepted
Date: 2026-12-20

## Context

`PLAN-phase2.md` 3.2 asks for `Bid`/`Award`/dispatch-instruction messages, bid acceptance against
a clearing price, delivery measurement against a baseline, and a settlement statement per product
per interval, across four products that behave differently enough to matter: day-ahead energy
clears against a published price; real-time energy never clears at all, it only settles a
deviation from the day-ahead award; capacity clears once per delivery year and carries a shortfall
penalty; reserves clear like energy but are paid for availability, not delivery.

## Decision

**Money on the wire is exact decimal text (`string limit_price_usd`, `string clearing_price_usd`),
never `float`/`double`.** Decision 0007's "float for state, double for accumulators" is a rule
about physical quantities, where a small rounding error is noise against a simulated signal. A
dollar amount has no such tolerance - a rounding error there is a real accounting discrepancy, and
`Settlements`' own promise ("settlement statements reconcile exactly") would be false if the
numbers feeding it had already lost precision in a `float`. `Vpp.Settlement` parses every price
with `decimal.Parse(..., NumberStyles.Number | NumberStyles.AllowLeadingSign,
CultureInfo.InvariantCulture)` and does every settlement computation in `decimal`, including
interval lengths - `IntervalDurationSeconds / 3600m` rather than `TimeSpan.TotalHours`'s `double`,
so a whole-second interval always converts to hours or days exactly.

**New `market.proto`: `Bid`, `Award`, `MarketCall`.** `MarketCall` is PLAN 3.2's "dispatch
instructions" item - a market-driven instruction to deliver (a called reserve, a capacity stress
event) - kept deliberately distinct from `dispatch.proto`'s `DispatchCommand`, which targets one
device. `MarketCall` targets what the market committed as a whole; translating that into device
commands is what 2.6-2.8 already built (`DispatchPublisherService.DispatchToPoolAsync`,
`ClosedLoopDriver`), and wiring `MarketCall` to that translation is 3.7's "full loop" job, not
3.2's. Adding only new messages and fields (nothing renumbered or removed) keeps `buf breaking`
trivially satisfied, and `Contracts.Tests`' reflection-based `SchemaCoverageTests` (PLAN.md 0.4)
covers the new messages' round-trip for free, the moment they exist.

**`MarketClearing.Clear` awards a bid in full or not at all - no partial awards.** PLAN 3.2 asks
only that "the market never awards more than was bid," not for partial clearing; awarding the full
`quantity_kw` whenever `limit_price_usd <= clearing price`, and nothing otherwise, satisfies that
by construction and keeps the function's contract simple. A bid is awarded only when a **published
price interval exactly matches its own interval** (same start, same length) - a partial overlap or
missing price produces no award, "unrepresentable" rather than a guessed blended price, the same
stance decision 0057 already takes for circuit headroom.

**Real-time energy bids are a caller error, not a silently-skipped product.** PLAN 3.2's own table
is explicit that real-time energy "settles [as] 5-minute deviations from day-ahead," with no
clearing step of its own - there is no real-time bid to accept or reject. `MarketClearing.Clear`
throws `ArgumentException` for a `RealTimeEnergy` bid rather than ignoring it, so a caller that
mistakenly tries to bid real-time energy finds out immediately rather than silently getting no
award and assuming it was rejected on price.

**One `SettleEnergy`/`SettleCapacity`/`SettleReserves` function per product, not one generic
function.** Each product's clearing price has a different real-world unit (day-ahead/reserves
$/MWh, capacity $/MW-day), so a single function would need an internal branch per product anyway;
separate functions keep each unit conversion visible in the function that uses it, consistent with
"three similar lines is better than a premature abstraction." `SettleEnergy` takes one `Award`
(the day-ahead leg) plus a real-time price and the interval's measured kWh, and settles both legs
in one statement - there being no separate real-time award to settle against is itself the reason
day-ahead and real-time are one function rather than two.

**Capacity's shortfall penalty distinguishes "no stress event" from "measured zero delivery."**
`SettleCapacity` takes `decimal? measuredKwDuringStress`: null means no stress event occurred in
the interval at all (no penalty is even evaluated), while `0m` is a real, fully-penalized
shortfall. Collapsing these into one sentinel (such as treating a missing measurement as zero)
would either let a real shortfall go unpenalized or penalize every non-stress interval for
delivering "zero" against an event that never happened.

**`DeliveryMeasurement`'s baseline is exactly what PLAN 3.2 asks for and nothing more**: the
home's own average net kWh (import minus export, decision 0001's sign convention) across whatever
`MeterInterval` rows the caller supplies as the baseline, compared against the event interval.
`SelectBaseline` implements "the home's own recent average for that hour" literally - same home,
same hour-of-day, within a configurable lookback window, excluding the event interval itself - as
a separate, separately-tested function from the arithmetic, so a baseline-selection policy change
later does not touch the measurement itself. 3.4's forecast baseline (recent history adjusted for
weather and override rate) is a different, harder problem for a later sub-phase; this is the
simple version 3.2 explicitly asks to keep simple.

**`Vpp.Settlement` is a new project, Contracts + `Vpp.Market` only.** It constructs and reads
`Bid`/`Award`/`MeterInterval` directly, the same way `Vpp.Dispatch` constructs `DispatchCommand`
directly - these are its actual domain objects, not something to wrap in a parallel plain-C#
type. `Vpp.Market` is the only other dependency, for `IPriceEngine` clearing-price lookups. No
infrastructure, no device-level `Vpp.*` projects: a market-clearing decision and a settlement
statement are pure functions of (bids, prices, measured delivery), enforced by a new
`Architecture.Tests` rule, `VppSettlement_references_nothing_but_contracts_and_market`.

## Consequences

- `MarketCall` has no consumer yet - nothing subscribes to it or translates it into a
  `DispatchSchedule`/pool dispatch. That wiring is 3.7's "full loop," which already has the pieces
  it needs (2.6-2.8's dispatch surfaces) and does not need `Vpp.Settlement` to anticipate it.
- Reserves settle for availability only; a called-but-undelivered reserve carries no penalty here,
  since PLAN 3.2 does not ask for one the way it explicitly does for capacity. A future phase that
  wants one has a natural home: `Settlements.SettleReserves`, alongside `SettleCapacity`'s existing
  shortfall pattern.
- `SettleEnergy`'s day-ahead/real-time coupling means a day-ahead award with no corresponding
  measured delivery cannot be settled on its own - the function always expects a `measuredKwh`
  value, which is appropriate for 3.2 (energy is always metered) but worth remembering if a future
  caller only has an award and no meter data yet.
