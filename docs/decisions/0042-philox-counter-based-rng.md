# 0042. Philox-4×32-10 as the engine's RNG

- **Status:** Accepted
- **Date:** 2026-12-11
- **Settles:** the algorithm choice [0008](0008-randomness.md) deliberately left open

## Context

Decision 0008 chose a **counter-based** generator and specified the coordinate tuple
`(global seed, home ID, stream/event type, sim time, draw index)`, but explicitly did not pin the
algorithm:

> The specific algorithm is **not yet pinned**. `PLAN.md` 1.5 requires known-answer tests against
> published reference vectors for whichever is chosen, and that choice deserves its own record when
> it is made.

This is that record. `PLAN.md` 1.5 also asks for uniform, normal, exponential and categorical
helpers, and for four groups of tests.

## Decision

### Philox-4×32-10

A keyed bijection from a 128-bit counter and 64-bit key to 128 bits of output, ten rounds, as
published in Salmon, Moraes, Dror and Shaw, *Parallel Random Numbers: As Easy as 1, 2, 3* (SC11).

**Why this rather than a hash.** A plain hash of the coordinate tuple would also be stateless and
order-independent, and 1.1's `SplitMix64` already does exactly that for city generation
([0038](0038-city-generation.md)). The deciding difference is **external verifiability**: Philox has
published known-answer vectors, so the implementation can be shown correct against something outside
this repository rather than merely shown self-consistent. That is precisely what 0008 deferred to
this item, and the section below shows it was not a formality.

The algorithm is written out in full in the class comment on `Philox4x32`, so a reviewer can check
the implementation against the paper rather than having to trust it.

### How the coordinates pack

```
key[0] = seed low 32           counter[0] = home id
key[1] = seed high 32          counter[1] = sim time, low 32 bits
                               counter[2] = (purpose << 16) | draw index
                               counter[3] = sim time, high 32 bits
```

Sim time's high word is carried rather than discarded. The low 32 bits cover 136 years of seconds so
it is zero in any plausible run, but truncating it would make two instants 136 years apart collide -
the sort of thing that works until a scenario sets its epoch far from the present.

Purpose and draw index **share** a counter word, 16 bits each, and both are range-checked rather
than masked. A silent overflow in either would shift bits into the other and alias two different
coordinates onto the same values, which is the one failure in this design that no statistical test
would reveal.

### `DrawPurpose`, not `RandomStream`

0008 calls this coordinate the "stream/event type". The enum is named `DrawPurpose` because CA1711
reserves the `Stream` suffix for `System.IO.Stream` types, and the analyzer is right that
`RandomStream` would mislead. **Its numeric values are a contract**: a purpose number is part of the
coordinate tuple, so renumbering one changes every value it ever produced. Append; never reorder.
The same rule as `HomeArchetype.All`'s ordering.

### Box-Muller for normals, and the reason is not speed

A ziggurat is faster, but it is **rejection-based**: the number of uniforms consumed depends on the
values drawn. Under a counter-based generator that is disqualifying - "draw index" would stop being
a fixed coordinate and start depending on the data, destroying the pure-function property the whole
design rests on. Box-Muller consumes exactly two uniforms every time, so the coordinate arithmetic
stays static.

The pair is returned rather than one value discarded, because Box-Muller produces two independent
normals from one Philox evaluation and the evaluation is the expensive part.

### Draw index has no default

0008 names the hazard - "forgetting to vary the draw index silently returns the same value" - and
asks the helpers to "make it awkward to hit". Every helper requires the argument, so it cannot be
omitted. It cannot be made impossible: passing a constant still compiles.

## What measurement changed

### The known-answer tests are the only thing that can tell Philox from not-Philox

This was demonstrated, not assumed. Moving the key bump so that it also happens before the **first**
round - a one-line error, and the most natural way to get the key schedule wrong - produces a
generator that is:

| Test group | Result with the wrong key schedule |
|---|---|
| Known-answer vectors | **3 of 3 fail** |
| Bijectivity, avalanche | pass |
| Determinism (4 tests) | pass |
| Statistical (13 tests: χ², KS, normal, exponential, categorical, per-bit) | **all pass** |

So a wrong Philox is still perfectly deterministic, perfectly order-independent, and statistically
indistinguishable from the real one by every other test in the suite - it simply agrees with no other
implementation in the world. **Eighteen passing tests say nothing about whether this is Philox.**
That is the entire justification for 0008's insistence on published vectors, and it is why the
vectors must never be "corrected" to match the implementation.

### Provenance of the vectors, stated plainly

The three vectors are the standard known-answer triple for `philox4x32` at 10 rounds from the
Random123 distribution's `kat_vectors` file. They were written from knowledge of that published set;
**nothing in this session had network access to fetch the file.** The implementation was written
independently from the algorithm definition in the paper.

Agreement between the two is therefore genuine cross-validation rather than circular: an
independently-derived implementation reproducing three remembered 128-bit vectors exactly is not an
accident. It is nonetheless worth one human check against upstream `kat_vectors`, and the test file
says so.

### Statistical tests here cannot be flaky, and that has a cost

Because the seed and coordinates are fixed, the χ² and KS tests are **deterministic** - a direct
consequence of the generator being a pure function, and a real benefit on a push tier. The cost is
that each row samples one path through the output space, so the uniform tests sweep three different
(purpose, instant, draw index) regions rather than one. Critical values are stated with their
confidence level and derivation; none was tuned to make a test pass.

### Figures

| Gate | After 1.4 | After 1.5 |
|---|---|---|
| `Sim.Core` line coverage | 94.74% | **94.6%** |
| `Sim.Core` branch coverage | 91.81% | **90.62%** |
| `Sim.Core` mutation score | 82.12% | **80.14%** (break 75) |
| Push-tier tests | 325 | **358** (1 skipped) |

**Mutation fell by two points and coverage by one.** Reported rather than buried: the generator adds
a lot of arithmetic whose mutants the known-answer vectors kill but whose surrounding helper
plumbing is less densely asserted. The margin over the break threshold is five points. Branch
coverage first came in at 89.77% before the edge-case tests were added, which is the same signal
1.3 and 1.4 each gave - new rejection paths that nothing exercises.

## Consequences

- 1.4's base-load statistical test now draws from `SimRandom` instead of the local `SplitMix64`
  placeholder it carried while this choice was open. That removes a duplicate generator and
  exercises Philox in the exact shape the engine will use it: one draw per home per instant on a
  named purpose.
- The engine wiring can now draw randomness inside `Parallel.For` over regions without putting
  decision 0008's thread-count independence at risk, which was the reason to do 1.5 first.
- `SplitMix64` in `Sim.CityBuilder` stays as it is. It is the *generation* RNG, pinned separately by
  0038, and city generation is single-threaded offline work with different requirements. Two
  generators with two justifications, not an inconsistency.

## Enforcement

- `tests/Sim.Core.Tests/Philox4x32KnownAnswerTests.cs` - the three published vectors, plus
  bijectivity and avalanche checks that hold independently of them.
- `tests/Sim.Core.Tests/SimRandomTests.cs` - determinism including call order and concurrency, and
  independence including that every coordinate actually changes the value.
- `tests/Sim.Core.Tests/SimRandomStatisticalTests.cs` - χ² and KS over three coordinate regions
  each, the three derived distributions against their parameters, and per-bit balance.
- `tests/Sim.Core.Tests/SimRandomEdgeCaseTests.cs` - the coordinate-field guards and every helper's
  rejections.
