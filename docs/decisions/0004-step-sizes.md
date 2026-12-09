# 0004. 1 s device physics, 5 min market and meter intervals

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Thermostat deadbands, battery ramp limits and vendor command delays act on the order of seconds;
modelling them coarser smears out the behaviour that makes a VPP interesting. Market settlement, by
contrast, works on metering intervals. One step size for both would either lose device behaviour or
waste an enormous amount of work.

## Decision

Two fixed rates:

- **1 second** for device physics in the reference engine.
- **5 minutes** for market intervals and `MeterInterval` energy.

The event-driven engine (`PLAN.md` 1.14) does not step at a fixed rate at all - it jumps to the next
event - but must reproduce the 1 s reference trajectories within tolerance. So 1 s defines
*correctness*, not the execution strategy.

## Consequences

- At 100,000 homes a 1 s step is 8.64 million home-steps per simulated day. That is what forces the
  struct-of-arrays layout, the zero-allocation step kernel, and ultimately the event-driven engine.
- Computed next-event times must agree with brute-force stepping to within the step size - a
  required analytical test in `PLAN.md` 1.14.
- 5 min divides the hour evenly, so interval boundaries never straddle an hour - which keeps
  hourly aggregation exact when comparing against EIA-930 hourly demand (`PLAN.md` 1.13).
  It is also believed to be a common advanced-metering interval, but **that has not been verified
  against Avista's actual metering**; if settlement intervals ever need to match a real tariff, check
  it rather than inheriting this number.
- Sub-second phenomena - inverter transients, protection, frequency response faster than a second -
  are out of scope by construction.

## Enforcement

`PLAN.md` 1.11 requires a conservation test that the sum of `MeterInterval` energies equals the
integral of each home's net load over the interval, tying the two rates together. The equivalence
suite ties the event-driven engine back to the 1 s reference.
