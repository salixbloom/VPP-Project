# 0097. No two water heaters alike, and no promises beyond the batteries

- **Status:** Accepted
- **Date:** 2026-12-27

## Context

On the worst-case day 99% of the city's water heaters ran in the same minute, just after 06:30. Every tank was the same: same
setting, same heat loss, and full at midnight. They all cooled to their turn-on temperature together.

That surge and the evening peak set off backup calls on all ten circuits at once. Each promised its circuit's whole need,
although the planned call already had almost every battery. In one 15,000-home session, 43 evening backup calls caused
about $11,100 of the $11,249 in penalties. One asked for 762 kW when the batteries it reached had 197 kW.

## Decision

- **Each home has its own water heater.** The setting is between 120 and 140 °F, as the owner asked. Heat loss is up to 35%
  above or below the typical 1.6 W/K. By the federal rating formula that spans efficiency ratings of about 0.86 to 0.92.
  Both come from the scenario's seed and the home's number, so a run still repeats exactly.
- **Tanks start anywhere between turning on and full,** which is 92 to 100% of their setting in °F. The owner suggested
  95%, give or take 5%, "or whatever is more realistic". A tank never sits below its turn-on point or above its setting
  for long, and it cools at a nearly steady rate, so every point in between is equally likely.
- **The safety cut-out moves from 60 to 76.7 °C (170 °F),** where real ones open. A 140 °F setting needs the room.
- **A hotter tank does not mean more hot water used.** People mix it to the same temperature at the tap.
- **A backup call promises what the free batteries accepted, not the whole need.** With none free there is no call, and
  the next check tries again. A planned call still stands in full, because it was promised a day ahead.
- **Every device reports once more as a run ends.** A call that ends with the run could otherwise wait forever for a
  battery whose last change was too small to report, and its owners were never paid.

## Consequences

The same 15,000-home day at 2.5 kW per home. The days with the VPP ran the real services:

| | Before | After |
|---|---|---|
| Most water heaters on at once | 99% | 19% |
| No VPP: most homes without power at once | 4,140 | 2,167 |
| With VPP: most homes without power at once | 1,338 | 0 |
| With VPP: penalties | $12,244 | $0 |
| With VPP: paid to owners | $74,321 (a second run, with $11,249 in penalties) | $74,229 |

- The calmer demand did most of this. After the change enough batteries were free for each backup call, so the smaller
  promise is proven by a test with nearly empty batteries, not by this day.
- Backup calls still happen: 35 on this day. Several circuits can call in the same five-minute check, because each
  looks after itself.
- The notice's forecast was made again from a simulated day without power cuts. Its planned call now runs from 16:00 to
  midnight.
- Hot water use is still a smooth morning and evening curve rather than separate showers, so real heaters vary more.
- Each heater uses about 14% more energy (5.81 kWh a day instead of 5.09), because the average setting is 10 °F higher.
  The check against Avista's real demand still passes, but closely: 16,839 kWh per home a year against a ceiling of 16,869,
  and a June 2021 correlation of 0.504 against a minimum of 0.50.

Sources: [A. O. Smith bulletin 31](https://www.hotwater.com/info-center/technical-bulletins/bulletin-31.html) (120 °F factory
setting, 150 °F maximum, 170 °F cut-out),
[Berkeley Lab on standby loss](https://hes-documentation.lbl.gov/calculation-methodology/calculation-of-energy-consumption/water-heater-energy-consumption/standby-heat-loss-coefficient).
The 0.86 to 0.92 range is our reading of common ratings, not a survey.

## Enforcement

`WaterHeaterVarietyTests`, `GridReliefServiceTests` and `WorstCaseTests`.
