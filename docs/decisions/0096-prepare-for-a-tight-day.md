# 0096. Prepare for a tight day, pay for batteries properly, and cut power when it is not enough

- **Status:** Accepted
- **Date:** 2026-12-26

## Context

On the 1,000-home worst-case day most enrolled batteries were already at their reserve when the calls began, so
calls missed their targets. Customers earned $1.87 between them, missing a target cost the VPP cents, and
nothing happened to anyone when power ran short. The owner asked for a harder day (15,000 homes, at first 3 kW of grid
power per home, blamed on emergency maintenance at a major power plant), for batteries to be charged
aggressively when the forecast expects a need, for a fixed fee for access to them, and for steeper penalties.

## Decision

- **The utility warns the VPP: `GRID_NOTICE_PATH`.** The notice gives the reason, the limit and the highest demand
  per home expected in each hour. The VPP still learns nothing from the simulator except through messages and
  this file. Without it nothing below happens, apart from the changes to calls on overloaded circuits,
  shortfall shares and which commands count as calls.
- **The day is planned at the start.** Hours expected above 85% of the limit become one call per circuit, sized
  to stay under it and to use at most 85% of the batteries' usable energy. If a circuit needs a call, its
  batteries charge from the grid at once, as fast as the circuit can spare, and are then held full. If none is
  needed they are left alone.
- **Backup calls are automatic.** Every five simulated minutes a circuit above 95% of its limit gets a 15-minute
  call from batteries not already on one, sized to bring it to 90%, or to what those batteries can give
  ([0097](0097-no-two-water-heaters-alike.md)).
- **An overload blocks only what makes it worse.** This amends 0059, which refused every command on an overloaded
  circuit, including the discharge that would relieve it. `GridConstraint` now says which way the overload runs.
- **Charging and holding are not calls,** so they do not count toward an owner's daily limit.
- **Emergency energy is measured at the battery.** Comparing the home's meter with ten minutes earlier credited or
  blamed the battery for sunset and air conditioning. Other products still settle at the meter.
- **Owners get $1.50 a day per enrolled battery, and $2 per kWh delivered in a call.** Wattsmart Battery pays about
  $1.52 a day for a 5 kW battery, and California's emergency program pays $2 per kWh.
- **Only the VPP pays for a shortfall.** In an emergency each missing kWh costs a year of capacity price spread
  over 30 hours, about $3.95 at the 2028/29 PJM price of $325 per MW-day. PJM's formula uses its net cost of new
  entry, for which the capacity price stands in here. PJM's yearly cap on penalties is not modeled. For ordinary
  capacity calls the rate is unchanged, but customers no longer bear 80% of it.
- **Power is cut when it still is not enough: `powerCuts`.** A circuit over its limit for five minutes in a row
  loses whole neighborhoods (transformers), in turn, until it is back to 95%. A cut lasts an hour, with at least
  an hour before the same homes lose power again, as Avista planned in June 2021. Solar and batteries in those
  homes stop too. It is opt-in, both engines agree, and checkpoints keep it.

## Consequences

These days came before [0097](0097-no-two-water-heaters-alike.md), which has newer figures.
The owner chose 2.5 kW per home after seeing these full 15,000-home days. Days with the VPP ran the real services:

| Grid limit | VPP | Demand peak | Most homes without power at once |
|---|---|---|---|
| 3 kW per home | none | 44.1 MW | 0 |
| 3 kW per home | planned as above | about 38 MW (10-minute samples) | 0 |
| 2.5 kW per home | none | 43.0 MW | 4,140 (12,179 over the day) |
| 2.5 kW per home | planned as above | not recorded | 1,338 |

- At 3 kW the enrolled batteries are full by about 01:30, every call meets its target (33,630 kWh against 32,181) and
  owners earn $72,535 between them, typically $21.99 each. The limit is passed only in bursts too short to cut
  power, so the VPP adds margin that day but does not prevent a blackout.
- At 2.5 kW the VPP paid $12,244 in penalties. Its calls hold one steady output for hours, so batteries already on a
  call cannot be raised for a short peak. Hourly targets would help.

- The notice's hourly forecast was made from a simulated day of the same scenario with rounding, so it is better
  than a real forecast would be. Backup calls exist for when it is wrong.
- Batteries do not keep their own home running during a cut, as some real ones can.
- Overloaded transformers still only raise figures. Cuts follow circuits.

Sources: [PJM Manual 18, revision 63, section 8.4A](https://www.pjm.com/-/media/DotCom/documents/manuals/m18),
[PJM 2028/29 auction](https://insidelines.pjm.com/pjm-capacity-auction-procures-138318-mw-of-generation-resources-as-work-continues-to-address-growing-electricity-demand/),
[Avista's planned outages](https://investor.avistacorp.com/node/25381).

## Enforcement

`GridReliefTests`, `GridReliefServiceTests`, `PowerCutsTests`, `WorstCaseTests`, `CapacityEventSettlementTests` and
`UtilityConstraintOracleTests`.
