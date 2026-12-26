# 0095. Heat solar panels in the sun, and add a worst-case day

Date: 2026-12-26

The size, grid limit and calls of `worst-case` are superseded by [0096](0096-prepare-for-a-tight-day.md).

## Context

The owner asked for a "worst-case" scenario: Spokane's record hot day, a grid that can supply only so much per
home, and solar panels that lose 25-35% of their rating at their hottest. Three things were missing. Panels
ignored temperature. The repeating day had one fixed shape. Generated test cities had no grid limit.

## Decision

- **Panels carry a temperature.** Each drifts toward `air + 0.0495 °C per W/m²` with a 15-minute time constant,
  and loses 0.47% of its rating per °C above 25 °C. The rise is Sandia's module temperature model for glass
  panels close to a roof in a light breeze, plus 1 °C for the cell. The loss is PVWatts' standard module. The
  time constant is an assumption, not a fitted value. Clouds over a home cool its panels.
- **It is opt-in: `solarPanelsHeat`.** Turning it on everywhere would change every existing scenario's output.
  With it on, homes with panels are stepped every second, because the panels are always drifting.
- **The fixed loss factor no longer claims to include temperature.** At 0.84 it is about what PVWatts gets from
  14% system losses and a 96% inverter, neither of which includes heat, so nothing is counted twice.
- **`weather.daily.temperatures` sets the day's shape.** The curve passes through every point and never
  overshoots one. If the day ends at a different temperature than it began, later days hold the last one.
- **`syntheticCity.gridKwPerHome` limits the grid.** Transformers, circuits and the substation are each rated
  at that many kW per home they serve. As with every rating, going over raises an alert and blocks VPP calls on
  that circuit. It does not cut power.
- **`worst-case` uses the owner's temperatures:** 77 °F at midnight, 100 at noon, 111 at 16:00, 87 at the next
  midnight. The official record, 109 °F at the airport on 2021-06-29, is 2 °F lower.

## Consequences

- Over the 1,000-home day the hottest panel reaches 84.9 °C at about 14:15 and loses 28.1%.
- Before any VPP calls, demand peaks at 2,956 kW just after 22:00, 59% of the 5,000 kW limit, so nothing overloads.
- The model has no wind. A real windy day would run cooler.

Sources: [Sandia module temperature model](https://pvpmc.sandia.gov/?p=388),
[PVWatts Version 5 Manual](https://www.osti.gov/biblio/1158421),
[record high](https://www.spokanepublicradio.org/regional-news/2021-07-07/several-inw-cities-recorded-record-high-temps-last-week).
