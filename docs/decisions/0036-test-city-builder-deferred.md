# 0036. `TestCityBuilder` and domain generators wait for Phase 1.1

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.7 asks for `Tests.Shared` with five things:

> `TestCityBuilder`, CsCheck generators, tolerance assertions, golden-file helpers and container
> fixtures

Three of those are domain-free and were built in 0.7. Two are not, and the difference is not a
matter of effort:

- **`TestCityBuilder`** is specified as "a fluent builder for tiny hand-specified cities, e.g. *3
  homes on 1 transformer; home 2 has a 10 kWh battery*". That sentence names homes, transformers,
  batteries and capacities - a city model.
- **Generators** are specified for "valid homes, devices, weather traces, scenarios and messages".
  Messages exist (0.4). Homes, devices, weather traces and scenarios do not.

At the time of writing, `Sim.Grid`, `Sim.Weather` and `Sim.CityBuilder` contain **nothing but
`AssemblyMarker`**, and `Sim.Core` contains only `Units` and the simulation clock. There is no home
type, no device type, no transformer, no circuit. `PLAN.md` **1.1** is where they arrive:

> `Sim.CityBuilder` generates a random synthetic city from parameters: home count, circuits,
> transformers per circuit, homes per transformer, device adoption rates, seed.
> Homes sorted by circuit, then transformer, so each region is a contiguous range in every array.

1.2 then fixes the state layout ("struct-of-arrays state: home arrays plus one table per device
type, each with `homeIdx[]`").

## Decision

**Defer `TestCityBuilder` and the home/device/weather/scenario generators to Phase 1.1**, where the
types they are built on are defined. Build the rest of `Tests.Shared` now:

| Item | Status |
|---|---|
| Tolerance assertions | **Built** - `Tolerance.cs`, domain-free |
| Golden-file helpers | **Built** - `GoldenFile.cs`, works over values and CSV |
| Container fixtures | **Built** - `MosquittoFixture`, `TimescaleFixture` |
| Message generators | Built, then removed 2026-12-27: only their own tests used them |
| `TestCityBuilder` | **Deferred to 1.1** |
| Home/device/weather/scenario generators | **Deferred to 1.1** |

The reason is not that it would be hard. It is that building a city builder now means **inventing
the city model inside a test helper**, and 1.1 would then either inherit a shape chosen for the
convenience of tests or contradict it. The struct-of-arrays layout in 1.2 exists for performance at
1,000,000 homes; a builder designed before that constraint is visible would likely encode an
object-per-home shape and quietly become an argument for the wrong design.

## Consequences

- `PLAN.md` 0.7's first checkbox is ticked as **partially** complete, with this record named. The
  box is not ticked as if the whole item were done, and it is not left blank as if nothing were.
- **1.1 inherits an obligation**, not just a nice-to-have: `TestCityBuilder` is listed in its
  dependency set, because 1.1's own property tests ("every home belongs to exactly one
  transformer") are far easier to write against a builder than against raw arrays.
- The helpers that *were* built are the ones 1.1 needs first anyway - tolerance comparison and
  golden files are what its determinism and round-trip tests are made of.
- Nothing in `Tests.Shared` currently references a simulation assembly. If that stays true, the
  helpers remain reusable by the VPP side too; if 1.1 adds a city reference, that is the moment to
  check it does not drag `Sim.*` into tests that should only see messages.

## Enforcement

None automatic - this is a scheduling decision, not an invariant. The signal that it is time is
simply that 1.1's types exist. `PLAN.md` 1.1 carries the reminder.
