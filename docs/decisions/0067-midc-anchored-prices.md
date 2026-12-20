# 0067. Mid-C anchored prices: real anchor, synthetic shape, and a metamorphic finding worth keeping

Status: Accepted
Date: 2026-12-20

## Context

`PLAN-phase2.md` 3.8 asks for a `NorthwestAnchored` engine that takes PJM's hourly/5-minute price
shape and scales each day so its on-peak average matches Mid-C's real daily on-peak price, plus a
metamorphic test: "the VPP commits less capacity or bids differently on Mid-C stress days than on
ordinary days."

## Decision

**The Mid-C anchor is real; the PJM shape it scales is not.** EIA's wholesale electricity markets
page republishes ICE's daily price index data, including "Mid C Peak," as a plain annual
spreadsheet - genuinely public, no key, no account, confirmed by downloading it this session the
same way decision 0061 confirmed PJM's capacity data. `data/midc.py` (the same pinned-checksum
`download`/`build` convention as `data/pjm.py`/`data/eia861.py`) extracted 229 real trading days
for 2024-12-26 through 2025-12-23, weighted-average on-peak prices included. PJM's own real
hourly/5-minute day-ahead shape remains synthetic, for the same reason decision 0061 left it
synthetic: it is still gated behind a Data Miner 2 key this session cannot obtain. The scaling
*engine* is what 3.8 asks for, and it is shape-agnostic - usable against a real PJM series the
moment one exists, with no change to `NorthwestAnchoredPrices` itself.

**Scaling multiplies every interval in a UTC calendar day by one factor - the ratio needed to
bring that day's own on-peak average to the Mid-C anchor - preserving the day's shape rather than
flattening it to the anchor.** A day with no Mid-C anchor (ICE's real trading calendar has gaps -
weekends, holidays) passes through unscaled: "unrepresentable" for that one day, not an error
that would otherwise reject an entire multi-year series over a handful of missing days.

**The metamorphic test's "commits less capacity" does not hold, and that is reported here as a
finding rather than engineered around.** Decision 0065 made every 3.5 bidder's quantity
deliberately price-independent, specifically to make "higher prices never reduce the quantity
offered" provable. Scaling a whole day by one factor preserves every hour's rank within that day
exactly, so `EnergyBidder`'s hour selection - and therefore how much energy budget capacity's own
bid is capped by (`Vpp.ClosedLoop`'s energy-before-capacity sequencing, decision 0068) - never
moves with the Mid-C anchor. Capacity's commitment on a stress day is bit-identical to an
ordinary day in this architecture, by construction. Forcing the test to show otherwise would have
meant either fabricating a mechanism this architecture does not actually have, or quietly
weakening decision 0065's own price-independence guarantee - both worse than stating the finding.

**What the metamorphic test demonstrates instead is PLAN's own "OR bids differently" alternative,
in its economic sense**: the identical bids (same hours, same quantities) clear against the real,
day-specific anchored price and settle for a materially different amount - $38.72/MWh's day
earns markedly more energy revenue than $28.72/MWh's day, for the same delivered energy. The bid
itself does not differ; what it is worth does, which is a real and honestly demonstrable
difference rather than a contrived one.

## Consequences

- If a future increment gives bidding a real reservation price above $0.00 (decision 0065's own
  "Consequences" already names this as the natural next step if a study shows money being left on
  the table), "commits less capacity on a stress day" becomes achievable for real: a
  price-sensitive bidder could choose to hold capacity back on an especially lucrative energy day.
  This decision's finding is what motivates that step, not a reason to avoid revisiting it.
- `NorthwestAnchoredPrices.Scale`'s real anchor data (`data/midc.py`) and PJM's still-synthetic
  shape (decision 0061) are independent gaps with independent resolutions - obtaining a PJM Data
  Miner 2 key unblocks the shape; nothing about Mid-C's own data needs to change either way.
