# 0064. Availability forecast: temperature-matched history, not a fitted coefficient

Status: Accepted
Date: 2026-12-20

## Context

`PLAN-phase2.md` 3.4 asks for a P50/P90 deliverable-kW forecast per pool per hour, using "recent
history for the same hour and day type, adjusted for forecast temperature, minus the observed
override/opt-out rate," with commitments using the conservative P90. "P90" in forecasting
convention (the same one wind and solar forecasts use) means the value actually delivered meets
or exceeds it about 90% of the time - the 10th percentile of the distribution, a *low* number,
which is exactly why it is the conservative one to commit against.

## Decision

**"Adjusted for forecast temperature" means filtering historical observations to those recorded
within a tolerance of the forecast temperature, not applying a fitted temperature-sensitivity
coefficient.** This solution has never measured how deliverable kW actually varies with
temperature for a real pool - inventing a slope would be exactly the kind of fabricated number
this project has avoided everywhere else (decision 0057's circuit headroom, decision 0059's
"reduced to zero," decision 0061's deferred keyed-feed parsing). Selecting from what genuinely
happened on similarly-cold-or-hot days is the honest version of the same idea: a composite
baseline, the same style real utility demand-response baselines (e.g. CAISO's 10-day method) use.

**`AvailabilityForecaster.Forecast` is a pure function over plain historical observations and
configuration numbers - `Vpp.Forecast` references nothing else in the solution, not even
`Contracts`, the same bar `Vpp.Market` already set for the same reason**: a quantile computation
needs no message schema and no live pool or event-history object. Whoever has a real `Pool`
(`Vpp.Pooling`) and a real override rate (`Vpp.Dispatch.EventHistory`) converts them to this
engine's own `HistoricalAvailability` rows and plain `float`s - the same deferred-wiring pattern
3.1-3.3 already used for `IPriceEngine`, `Bid`/`Award`, and the peak-event detector.

**The exceedance quantile is the standard nearest-rank linear-interpolation percentile**, computed
at rank `(1 - p) × (n - 1)` for exceedance probability `p` - monotonically nonincreasing in `p` by
construction, so P90 never exceeds P50 for the same sample without needing a separate check.

**The forecast is clamped to the pool's currently eligible rated kW, which is also what makes "more
devices offline never increases the forecast" true without extra logic**: a smaller eligible fleet
means a smaller clamp bound, and the clamp is monotonic in that bound by definition. "Worse
weather never increases the forecast" is not something the algorithm can guarantee for arbitrary
historical data - a composite baseline only reflects whatever relationship the data itself has
between temperature and availability - so it is tested as "the algorithm does not invert a
monotonic input," using deliberately constructed history, rather than as "the world is
monotonic," which this function has no way to know.

**No history for the requested (hour, day type, temperature window) throws rather than returning
a guess.** The same "unrepresentable, not wrong" stance this project has taken everywhere a
genuine absence of data exists.

**The `Backtest` test validates calibration against a deterministic historical sample, never
`System.Random`** - matching this solution's existing Property-test convention. A full simulated
year through the whole engine was considered and rejected: the 90%-exceedance claim is a property
of the quantile function itself, exactly and deterministically checkable against N evenly spaced
values (a nearest-rank P90 over N values is exceeded by exactly the top ~10% of them, computable
in closed form), not something that needs a year of simulated physics to demonstrate. A
non-uniform, deterministically constructed distribution (a triangular shape built from a formula,
not sampled) checks the claim is not an artifact of uniform test data specifically.

## Consequences

- `AvailabilityForecaster` has no connection yet to a live `Pool`, `EventHistory`, or a real
  weather forecast feed. That integration - building `HistoricalAvailability` rows from
  `Vpp.Pooling`'s and `Vpp.Dispatch`'s real data, and sourcing a real forecast temperature - is a
  `Market.Sim`-host-level concern for a later increment, the same status 3.1's `data/pjm.py`
  keyed feeds and 3.2's `MarketCall` wiring are already in.
- The temperature-tolerance window is a single caller-supplied number, not an adaptive bandwidth;
  a future increment that finds the simple tolerance too coarse (too few matching observations on
  an unusual day) has a natural place to widen it without touching the quantile math itself.
