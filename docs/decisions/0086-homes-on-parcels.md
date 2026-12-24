# 0086. Put homes on real Spokane parcels and grow circuits around them

Date: 2026-12-24

## Context

Homes were drawn as squares of evenly spaced dots (decision 0069), because no real coordinates existed.
Clouds cross those positions (decision 0082), so a shadow swept over a checkerboard whose size was also
invented. Washington publishes parcels for the whole state as open data.

## Decision

- **A synthetic city may ask for `"placement": "spokaneParcels"`.** Each home takes a different
  residential parcel, chosen at random from the scenario seed. The map square is 20 km wide, and
  clouds use that real distance. The checked-in 1,000- and 75,000-home scenarios use it.
- **Circuits grow from central homes.** Homes are first split into equal compact shares. Each center then
  moves to the middle of the homes nearest it, 25 times, and settles on a real home. Circuits are
  numbered west to east. Every radius grows 50 m at a time, circuit 1 first, until all homes are covered.
  A home joins the first circuit to reach it, so in an overlap the lower number wins.
- **Transformers serve neighbors.** A circuit gets as many as it needs for its homes.
- **Only a position rounded to 10 m is kept.** No address, owner or parcel number is requested.
  The dashboard says that every home is simulated.
- **Positions travel in the registry** as optional fields. The dashboard falls back to the grid without them.
- Positions are part of a checkpoint's identity, because moving homes changes their sunlight.

## Consequences

- Circuits differ in size: 229 to 2,582 homes at 75,000 homes, instead of 1,500 each. Small ones may have too
  few enrolled batteries to form a pool.
- Results for the four scenarios change, and their older checkpoints no longer load.
- Circuits, transformers and substations are still invented. They are not Avista's.
- The source has one position per parcel, so an apartment building counts as one home. The
  97,446-home Spokane city (from census data) keeps the grid, because it has more homes than parcels.
- A straight-line circle ignores the river, so a circuit can cross it.
- Broken clouds are redrawn for a map this size: 1.8 km across instead of 0.9, with a third layer of finer
  detail, softer edges, and each layer turned a different way so they no longer look square. They
  still cover about half the ground. This changes broken-cloud results in every city.
- The cloud picture sent to the map went from 32 to 128 cells a side. It shows pale clouds over green
  ground, instead of dark patches on brown. Each new sky is smoothed once into a texture, not on
  every frame, so drawing costs what it did before.
- Real lots are unevenly spaced, so each home's ring is sized to its nearest neighbor and stops just
  short of halfway there. Rings in a circuit never touch. Where that leaves no room for a readable
  ring, it is hidden until the operator zooms in. In the city view, called homes pulse inside their
  own square instead of rippling.
