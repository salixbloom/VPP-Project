# 0045. Sampling Spokane weather

- **Status:** Accepted
- **Date:** 2026-12-12

## Decision

The reference engine accepts an optional `IWeatherSource` and samples it once at the start
of each simulated step, before any regions start. All regions share that step's two values.
The engine's weather contract lives in `Sim.Core`. `Sim.Weather` implements it, so the engine
keeps its existing dependency boundary. Callers can still supply the state values directly.

`SpokaneWeather.Load` reads the normalized `kgeg-temperature.csv` and `kgeg-irradiance.csv`
from `PLAN.md` 1.7. The caller supplies the scenario's fixed epoch. UTC calendar conversion
occurs during loading. Each channel is stored independently and interpolated on its native
time grid. The shared valid interval includes both endpoints. Requests outside the overlap
fail before the engine advances. Positions between readings are sampled linearly, including
the occasional longer observation gap. The pinned 2021 input has a longest KGEG gap of three
hours and regular hourly NSRDB values.

The solar CSV contains hourly mean global horizontal irradiance (GHI) in W/m². Phase 1.8
treats these values as samples at their UTC labels and uses GHI as a proxy for the PV model's
plane-of-array input. This keeps the source values at their timestamps. The interpolated
curve is an approximation of subhourly irradiance and does not preserve each original
hourly mean. It has no panel orientation or local shading model.

The synthetic overlays apply a seven-day heat dome (+9 °C), four-day Arctic cold snap
(−20 °C) or seven-day wildfire smoke period (65% less irradiance at peak). Each ramps for
one day at either end and returns the baseline outside its window. These are fixed stress
cases. The smoke overlay represents the effect on available sunlight.

## Verification and use

The Docker-free suite covers exact source timestamps, bounded interpolation, all overlay
boundaries, the stored heat-dome trace and bitwise agreement between serial and parallel
engine steps. The stored CSV was authored from the test baseline and the closed-form
one-day ramps. Review changes to its expectations explicitly.

Once the Spokane source pipeline has produced its CSVs, a historical scenario can compose
the loader directly with the engine by passing `weather: SpokaneWeather.Load(dataDirectory, epoch)`
to `ReferenceEngine`. Choose an epoch in the covered interval for a run starting at sim second
zero. Use a midnight UTC epoch with the default Spokane offset to align the historical
timestamps with the local daily schedules. For a different epoch time of day, add that
time of day in seconds to the fixed local UTC offset passed to the engine.
Phase 1.12 owns scenario configuration, including the clock and weather settings at the
host entry point.
