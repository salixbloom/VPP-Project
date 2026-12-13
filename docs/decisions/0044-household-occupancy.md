# 0044. Household schedules, occupant loads and EV sessions

- **Status:** Accepted
- **Date:** 2026-12-11

## Decision

Store one schedule index per home in city file version 3. City generation uses a separate
SplitMix64 stream for schedule assignment and accepts relative weights. An unspecified mix
weights the four profiles equally. Regenerate older city files using the original parameters
and seed, consistent with the city's existing file-version policy.

Use Philox keyed by seed, home ID and local day to draw commute times. Use a separate draw
index for each occupancy behavior. Vacation blocks are redrawn each simulated year and may
overlap, so the realized absence can fall below the configured budget. Schedule targets and
weights are synthetic and operate in fixed-offset local time.

Sample household presence at the start of each reference step. Use it to drive occupant heat
gains and hot-water draws. A return from a scheduled commute starts an EV session that continues
until the next departure or the start of a vacation. Cap charger power at its nameplate rating,
average it over the step and integrate battery energy from final metered power.
Vehicle demand starts with the first modeled arrival. The reference engine uses a one-second
step. Boundary tests also exercise two-second steps that overlap a single session boundary.

## Consequences

The shift-work profile represents an evening shift with a same-day return. Overnight shifts,
weekend-specific schedules and errands are outside these profiles. Work-from-home and retired
households have no modeled EV charging trips. The thermostat retains its existing schedule and
receives the occupancy heat gain as a separate physical input.

Override and opt-out probabilities use discomfort and duration in seconds. Their deterministic
decisions are available to Phase 3, which owns dispatch event handling.
