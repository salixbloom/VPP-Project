# 0038. City generation: pinned hash, authoritative home count, model in `Sim.Core`

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 1.1 asks for a synthetic city builder with a versioned binary file format, a fixed sort
order, and a byte-identical output for the same parameters and seed. Building it forced four
decisions that the plan does not settle.

## Decision

### 1. An algorithm pinned in this repository, not `Random`, and not 0008's RNG either

1.1 requires that the same parameters and seed produce a **byte-identical** file, and 1.12 builds
golden files on that. `Random` cannot underwrite it: the framework does not guarantee its sequence
across .NET versions, and it changed in practice at .NET 6. A city regenerated after an SDK upgrade
would then differ for no reason in this repository, and every golden file would appear to regress.
Pinning **SplitMix64** in `Sim.CityBuilder` makes the guarantee ours - the only way a determinism
claim of this kind can be honest.

It is equally **not** the counter-based RNG from [0008](0008-randomness.md). That record mandates a
Philox-style generator for the *engine*, where draws must be reproducible at any thread count and in
any visitation order, and it deliberately leaves the algorithm unpinned because `PLAN.md` 1.5 chooses
it against published reference vectors. Choosing one here would pre-empt 1.5 for the wrong reasons -
the mistake [0036](0036-test-city-builder-deferred.md) avoided with `TestCityBuilder`.

City generation is nonetheless used in a counter-based **style**: every draw is a pure hash of
(seed, stream, home index), with no mutable state. That buys a property worth having now - adding
homes does not reshuffle the devices of homes that already existed - which a sequential stream would
destroy. Streams are explicitly numbered and **must never be reordered or reused**, because their
numbers are part of what makes a seed reproduce a city.

### 2. Home count is authoritative; the other three size parameters are capacity

`PLAN.md` 1.1 lists "home count, circuits, transformers per circuit, homes per transformer", which
**over-determine** the city. Three readings are possible when they disagree: derive the home count,
derive the transformer count, or reject the input. Silently preferring one would let a typo produce a
plausible city of the wrong size.

The rule: **home count wins, the rest define capacity, and capacity must be sufficient or the
parameters are rejected.** Homes are then spread as evenly as possible, so a city may have
transformers that are not full - realistic - but never a home with nowhere to live. `SubstationCount`
is added as a parameter the plan does not list, because 1.1's own property test ("every circuit to
one substation") cannot be written without it.

### 3. The city model lives in `Sim.Core`; only generation lives in `Sim.CityBuilder`

`PLAN.md`'s layout calls `Sim.Core` "homes, thermal, devices, engines" and `Sim.CityBuilder` "offline
tool that builds the city file". So the model and the file format - which the engine must *load* -
are in `Sim.Core`, and only the random generation is in the tool. Arrays are exposed as
`ReadOnlySpan<T>` over private fields: a loaded city is input, the engine's mutable per-tick state is
separate (1.2), and handing out writable arrays would let any caller corrupt the topology every later
invariant depends on. It also keeps access zero-copy, which the defensive copies CA1819 would
otherwise push towards would destroy at 1,000,000 homes.

### 4. `DeviceKind` is duplicated rather than shared with `Contracts`

`Sim.Core` references **nothing**, and that is worth keeping for the hot path - reusing
`Contracts.V1.DeviceKind` would pull Google.Protobuf into it. The deeper reason is direction: the
model should drive the wire format, so a proto renumbering must not be able to change engine
semantics.

The cost is the obvious one, and it is **mitigated rather than accepted**:
`Architecture.Tests.DeviceKindAgreementTests` asserts the two enums name the same things with the
same numbers, and that zero means unspecified on both sides. Without that test this would be two
enums drifting quietly, which is strictly worse than the coupling it avoids.

## Consequences

- A city is cheap to regenerate from its parameters, so the file format has **no
  backward-compatible reader**: a wrong version fails loudly with both version numbers and what to
  do. 1.1 asks for exactly that, not for old files to keep working.
- Every multi-byte value is little-endian via `BinaryPrimitives`, so a city written on one machine
  loads and hashes identically on another. `BitConverter` would silently be host-ordered.
- Booleans are one byte, not bit-packed. Bit-packing would make each column's size depend on the
  count's remainder, and a byte-identical guarantee is easier to keep when every column is exactly
  count x element size.
- Nameplate values and adoption rates are **placeholders, deliberately round**, so nobody mistakes
  them for data. 1.3 (thermal/HVAC) and 1.4 (devices) own the device models and 1.13 owns validation against reality.

## Two things measurement changed

**The coverage gate was measuring one test project per module, which is wrong.** `Sim.Core`'s city
code is exercised from `Sim.CityBuilder.Tests` and `Tests.Shared.Tests`, not from `Sim.Core.Tests`,
so the gate failed at 54.74% while the code was in fact well covered - a partial measurement, not
missing tests. `scripts/coverage.sh` now merges runs per module with `coverlet --merge-with` and
applies the threshold to the merged total, which reads 93.96% line / 88.73% branch. Note coverlet
treats `--output` as a literal file name unless it ends in a separator, in which case it writes
`coverage.json` beside the cobertura file - without the separator the merge chain silently has
nothing to read, which cost a debugging pass.

**A generator reached an asserted edge by luck.** `CityGenerators.CityWithDevices` first drew an
adoption percentage in [0, 100] and relied on it landing exactly on 0 to produce a device-free city -
about 1 chance in 101 per iteration, making the test that asserts that edge fail roughly one run in
seven. It passed under `dotnet test` and failed under coverlet purely because the seeds differed.
Replaced with three explicit modes (none, partial, all). **An edge a test asserts on must be
reachable by construction, not by luck** - and a flaky test that only shows up in one runner is
worse than one that fails consistently.

## Enforcement

- `tests/Sim.CityBuilder.Tests` - 1.1's six required tests: containment, range tiling, adoption
  rates against a 4-sigma statistical bound, determinism, round trip, and the version failure. Plus
  the CLI parser, because a silently ignored flag would generate a default city while appearing to
  honour the request.
- `tests/Architecture.Tests/DeviceKindAgreementTests.cs` - the duplicated enum cannot drift.
- `scripts/coverage.sh` - `Sim.Core` 85, `Contracts` 88, `Tests.Shared` 80, `Sim.CityBuilder` 75,
  each merged across every test project that exercises the module.
