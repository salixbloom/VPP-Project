# 0082. Clouds dim each home's sunlight as they pass

Date: 2026-12-23

## Context

Synthetic weather gave the whole city one irradiance on a perfect curve. Solar never dipped, so the
VPP was never tested against passing cloud. Applying patchy cloud to one citywide number would switch
every array on and off together, which overstates the swing the city sees.

## Decision

- **Six skies**, as the share of the scenario's irradiance that reaches the ground:

  | Sky | Sunlight | Behavior |
  |---|---|---|
  | `clear` | 100% | even |
  | `thinCloud` | 85-95% | nearly even across the city, changing slowly |
  | `brokenCloud` | 0-100% | separate shadows with soft edges, covering about half the ground |
  | `overcastLow` | 20-45% | nearly even, changing slowly |
  | `overcastMedium` | 10-25% | as above |
  | `overcastHigh` | 5-10% | as above |

  These multiply the season's own sunlight. On the winter day scenario, high overcast all day leaves
  panels under 1% of their rated output averaged over 24 hours, and up to 3.4% at its brightest moment.

- **Sunlight differs by home.** A cloud field drifts over the city, and each home reads it at its own
  position. It is a pure function of seed, position and time (decision 0008), so both engines, any
  thread count and a restored run agree.
- **Positions are the dashboard map's.** They are invented (decision 0069), so `Contracts.CityLayout`
  now holds the layout for both sides. A shadow drawn over a home is the one dimming its panels.
- **Skies change over five minutes**, so an operator's choice does not cause a step in output. A
  scenario plans them in `weather.sky`. An operator picks one on the Controls tab, through
  `POST /control/sky`, and it holds until the scenario's next change.
- **Historical weather has no sky setting**: its measured irradiance already includes the clouds.
- Checkpoints carry the operator's skies (format version 4). Older versions still restore.
- The day scenarios use skies: summer has thin cloud then broken cloud around midday, and winter
  works through all three severities of overcast before the cloud breaks. The 40-minute test city stays clear.

## Consequences

- Broken-cloud shadows drop to 0%, as requested. Real shadows are lighter: some diffuse light still
  arrives when cloud blocks the sun
  ([PVGIS](https://joint-research-centre.ec.europa.eu/photovoltaic-geographical-information-system-pvgis/general-information/data-sources-calculation-methods_en)).
- The season comes from the scenario's own irradiance. It is not worked out from the date.
- Cloud size (about 0.9 km, since raised to 1.8 km by decision 0086), wind (8.5 m/s) and circuit width (1.5 km) are synthetic. They are not
  fitted to Spokane measurements.
- Clouds do not change temperature. Use a temperature adjustment for that.
- The map's Clouds button hides them from view only; homes still lose the sunlight. It is grayed out while no
  cloud is over the map. The choice lasts until the page is reloaded.
- Replay does not show clouds on the map, because recorded frames do not store the sky.
- At 75,000 homes, clouds added about 0.4 ms to a 2.3 ms reference step.
