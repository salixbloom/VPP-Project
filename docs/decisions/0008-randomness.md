# 0008. Counter-based RNG, not sequential streams

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

Randomness is needed for occupant behaviour, base-load noise, comms faults and device quirks - while
producing bit-identical results for the same seed at any thread count (`PLAN.md` guiding
principle 3). A conventional sequential PRNG cannot do that: results depend on the order draws are
requested, which depends on scheduling. Per-home PRNG instances would fix the ordering but cost
memory at 1,000,000 homes and still break when the event-driven engine visits homes in a different
order.

## Decision

A **counter-based RNG** (Philox-style). Every value is a pure function of:

```
(global seed, home ID, stream/event type, sim time, draw index)
```

There is no mutable RNG state. A value can be computed at any time, on any thread, in any order, and
is always the same.

~~The specific algorithm is **not yet pinned**. `PLAN.md` 1.5 requires known-answer tests against
published reference vectors for whichever is chosen, and that choice deserves its own record when
it is made.~~

**SETTLED** 2026-12-11 by [0042](0042-philox-counter-based-rng.md): **Philox-4x32-10**, verified
against three published known-answer vectors. That record also shows the vectors were not a
formality - with the key schedule subtly wrong, all three fail while every determinism and
statistical test in the suite still passes, so the external reference is the only thing that
distinguishes Philox from a plausible impostor.

## Consequences

- Determinism is independent of thread count, visitation order and engine choice. This is the single
  decision that makes the reference and event-driven engines comparable at all.
- Changing one home's ID or one stream cannot perturb another home's values, so adding a device type
  does not invalidate existing golden files.
- No per-home RNG state to store or snapshot.
- Each draw costs a cipher-like computation rather than a cheap state update. Acceptable, and it
  vectorises.
- Every call site must supply the full coordinate tuple. Forgetting to vary the draw index silently
  returns the same value - a real hazard the helpers must make awkward to hit.

## Enforcement

`PLAN.md` 1.5: determinism tests (same inputs, any call order), independence tests (changing one
home or stream changes nothing else), statistical tests (chi-square and Kolmogorov-Smirnov over
large samples), and known-answer reference vectors.
