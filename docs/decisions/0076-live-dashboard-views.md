# 0076. Live dispatch, availability forecast and capacity settlement views

Status: Accepted
Date: 2026-12-21

## Context and decision

The operator dashboard had a dispatch firing log, an unconnected forecast view and a
ledger reader without a live settlement producer. Connect these views using the existing
pool, dispatch, metering, quantile and settlement engines through the host HTTP surfaces.

Use a bounded, reproducible 1,000-home test scenario with two 500-home circuits.
Thirty percent battery adoption and 80% enrollment exercise the 100 kW aggregation rule
under the RtoBaaja2108 counterfactual. Other adoption assumptions retain the synthetic defaults.
The scenario runs at 10x for interactive use; browser acceptance uses 20x on the same seed.
Test batteries start at 80% state of charge. Two 200 kW, 600-second calls begin at 600
and 1,200 sim seconds. The first run demonstrated that the existing empty initial
battery state cannot support a capacity event even when the nameplate-based pool is
eligible. Initial charge is consequently an explicit scenario input, preserving the
original default for all other scenarios and their checkpoints.

The availability forecast records observations from the actual pool projection every
60 simulated seconds and makes a five-minute-ahead empirical P50/P90 forecast using the
last 900 seconds of observations. It requires a minimum of three samples, excludes
non-poolable circuits and clamps estimates to currently eligible nameplate capacity.
The live observation uses the dispatcher's sustainable-discharge bound, communication
confidence, enrollment and reserve floor over a five-minute dispatch.
The earlier forecast is retained when its target observation arrives. The displayed
actual is estimated poolable capacity computed from live telemetry and eligibility.
Metered event performance is a separate observation. The day-ahead weather-matched
forecast engine remains available for studies.

For aligned capacity events, read the dispatched homes' durable five-minute meter
intervals and compare net kWh during each event interval with their average over the
preceding two or three completed non-event intervals (within 900 seconds).
Require every event interval and at least two baseline intervals for every dispatched
home before the measurement may settle. A home contributes once, apportioned among its
committed devices in proportion to commanded discharge kW. Overlapping scheduled calls
on the same circuit are excluded from settlement to avoid counting one response twice.

Opt-in Market.Sim capacity settlement accepts only the wholesale counterfactual profile.
The scheduled allocations are the test capacity commitments, with a synthetic clearing
rate of $300/MW-day prorated for the event duration, a $0.01/kW shortfall charge and
an 80% customer share of revenue and penalties. Negative delivery counts as zero
against the capacity commitment. The rates may be configured for a test and have no
external price-feed dependency. Use the existing capacity settlement and exact
revenue split formulas, and record revenue and penalties as separate append-only
ledger entries. The event's complete batch is written atomically and duplicate keys
are ignored on retry.

## Consequences

Forecasts are provisional short-horizon availability estimates; the dashboard exposes
their sample counts, issue times and matched-observation error. The short-run baseline
uses nearby meter intervals so the demo can complete within 40 simulated minutes.
The signed meter differences can include natural household load changes. The selected
sample scenario uses constant weather, and no historical or observed market-price
inputs are implied.

The scheduler and forecast history are in-memory run state, while the meter and
settlement rows are durable within the AppHost database. Cross-run restoration and
historical replay of event/forecast views, automated wholesale bidding, energy/reserve
settlement, and a live SpokaneToday utility event program remain future integration work.

## Enforcement

Docker-free tests verify a previously issued forecast remains unchanged when the actual
arrives, the meter baseline and coverage rules, per-home allocation of delivery, and exact
capacity revenue and penalty accounting. The 1,000-home AppHost Playwright test checks the
real dashboard, ingest API and ledger after both events, including matched forecast values
and meter delivery coverage.

The final 1,000-home browser run displayed 1,000 metered homes. Both 200 kW calls were
allocated and accepted in full, with 42 acknowledgements and 42 metered homes each.
The measured delivery was 189.98 and 196.10 kW, totaling 64.35 kWh at dashboard display precision.
At sim second 1,200 the aggregate forecast recorded 13 matched forecasts and 25.3 kW
P50 mean absolute error. The two events produced $0.83 revenue, $0.44 penalties and
$0.39 net settlement, including $0.31 customer and $0.08 VPP shares at display precision.
Screenshots and logs are under `artifacts/live-dashboard-views` in the feature worktree.
