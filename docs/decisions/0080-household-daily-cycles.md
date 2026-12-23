# 0080. Household daily cycles

Date: 2026-12-22

## Context

Lights were hidden inside base load. Every home in a generated city followed its archetype's one
thermostat schedule. Hot-water heat ignored how cold the incoming water was. The dashboard test run
also held one outdoor temperature for 40 minutes, so none of the daily behavior could be seen.

## Decision

- **Lights** are their own device kind, `Lighting`, one per generated home. They spike around 07:00,
  drop by midday, rise to a 21:00 peak and reach night level by 01:00. Each home's day is shifted by
  up to 45 minutes, and an empty home keeps only night lights on. Daily energy is 654 kWh a year, the
  US household mean in [EIA's 2020 survey](https://www.eia.gov/consumption/residential/); the shape
  is synthetic. That energy is taken out of the home's base load, so it is not counted twice.
- **Thermostats.** Each generated home gets a preferred day temperature of 20-24 °C (68-75 °F), a
  night one 1-4 °C cooler but at least 17.8 °C (64 °F), and its own wake and sleep hours. It heats
  1.1 °C below the preference and cools 1.1 °C above. With the 1 °C deadband, homes stay within
  60-80 °F, tested at constant -20 °C and 38 °C. Cities over 256 homes share 256 profiles.
- **No comfort heating in warm weather.** From 12.8 °C (55 °F) outdoors, generated homes heat only to
  16.7 °C (62 °F). Without this, homes ran 10 kW electric heat on July mornings to reach their
  daytime preference. Saved and Spokane cities are unchanged.
- **Hot water.** Use peaks around 07:00 and 20:30 (previously 19:00), only while someone is home.
  Litres are not simulated. The heat drawn is scaled by how far the incoming water is below the
  tank's 49 °C: 38 °F water at -15 °C outdoors or colder, 55 °F at 10 °C, 77 °F at 35 °C or hotter.
  At 10 °C the scale is 1, so existing household figures keep their meaning.
- **`weather.daily`** gives a scenario a repeating temperature and sun cycle. Two full-day
  1,000-home scenarios use it, with electric heating and cooling at every home. Enrolled batteries
  charge at 2.5 kW from 10:00 to 15:00, and the VPP calls on them at 07:00-09:00 and 17:00-21:00,
  one circuit an hour.

## Consequences

- Incoming water follows the air at once. A real main lags by weeks, so this overstates the swing
  within a day. Smoothing it would need another saved state value.
- Lights send telemetry, so a generated city has one more device per home. They are listed last, so
  other device IDs are unchanged. Generated cities now use city file version 4.
- The Spokane city keeps its ResStock thermostats, which are not limited to 60-80 °F, and keeps
  lights inside base load, because both were checked against measured demand. The hot-water changes
  do apply to it. **Its demand validation has not been rerun since**: the source data is not in
  this checkout.
- Checkpoints of generated cities made before this change will not restore, as the city differs.
