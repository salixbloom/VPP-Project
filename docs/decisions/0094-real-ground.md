# 0094. Draw real terrain and plot borders under homes on real plots

Date: 2026-12-25

## Context

Homes stand on real Spokane plots (decision 0086), but the map drew flat ground under them, so nothing said
where they were. In a circuit, each square was sized by the distance to its nearest neighbor. Isolated homes
looked bigger, which read as a bigger plot or a bigger load.

## Decision

- **Height lines, light shading and water under the homes.** Elevation is from the USGS 3D Elevation Program
  and water from the National Hydrography Dataset, both public domain. `data/terrain.py` turns them into one
  picture with height (to 1/8 m, lightly smoothed) and water, and the theme supplies the colors. The browser
  draws the lines from the heights, so they stay thin at any zoom: every 20 m, then 10 m and 5 m closer in,
  and heavier every 100 m. Where slopes would pack lines solid, they fade. Each view is drawn once and
  reused until the map moves, because without a graphics card drawing it with every reading made a redraw
  3.5 times slower. Strong shading alone was tried first and drew the eye away from the homes.
- **Plot borders once zoomed in.** They come from the state's open parcel layer: 409,114 lines, every land use,
  rounded to 1 m. They fade in between 3x and 8x zoom, because a plot is smaller than a pixel before that. The
  browser fetches the file the first time it is needed, and draws only the tiles on screen.
- **Only for cities on real plots.** The map feed says whether every home has a real position. A city on the
  invented grid keeps plain ground, because real hills under invented positions would be false.
- **Every square in a view is the same size.** In a circuit it follows how tightly the homes are packed.
  Ripples are one size too, and wait until three homes in four have room for one. A home whose ripple would
  touch a neighbor's shows none.

## Consequences

- The repository gains 4.0 MB: a 0.7 MB picture and 3.3 MB of lines.
- Outlines carry no owner, address or parcel number. They are still real plots, so a simulated home can be
  matched to a real one. Its readings are invented, and the map says so.
- A home's position is still rounded to 10 m (decision 0086), so a square can sit slightly off its plot's middle.
- Lines within a meter of straight are straightened, so borders are for orientation, not survey.
- Smoothing rounds off anything narrower than about 50 m, so height lines are for orientation too.
- Hills and water are only drawn. They do not change sunlight, clouds or circuits.
- Replay shows the ground without clouds, as it already did not record them.
