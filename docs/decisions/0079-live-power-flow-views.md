# 0079. Live power flow in the sector and home views

## Context

Selecting a circuit only colored its homes, and selecting a home only listed its devices. Neither
showed which way power was moving or what was using it.

## Decision

- **Live readings, not the meter.** These views use current device power. The meter's five-minute
  average cannot be split by device, and after a dispatch starts it can point the opposite way.
  `HomeMapRow.LiveKw` carries the live sum beside the unchanged `NetLoadKw`, and labels say which
  is shown. The city map keeps the metered value.
- **Ripples.** In a selected circuit, rings expand from homes sending power and contract into homes
  drawing it. Rings are square, like
  the homes, and stop short of halfway to the nearest home (decision 0086). Strength follows kW. They run on the GPU at up to 30 frames a second, only while a
  circuit is selected.
- **Home diagram.** The map zooms to the home and an SVG diagram opens over it. The grid and VPP
  connect to an electric panel, which connects to one node per device kind.
- **The VPP is an attribution, not a wire.** Its power travels over the grid connection. The VPP
  node shows the part of the grid exchange that a dispatched device accounts for, in the same
  direction, and the grid node shows the rest. The panel always balances. Dispatched power the home
  itself uses reaches neither, and the node then reads "Used at home".
- **Usage and supply gauges.** One semicircle splits current consumption by device kind for the city, the circuit
  and the home. Percentages use largest-remainder rounding, so they total exactly 100. A second
  gauge splits supply into net grid import, solar, batteries the VPP is directing and batteries acting
  on their own (labeled "Battery discharge"; charging is "Battery charge"). Homes exporting without a VPP call are not counted as VPP power. When local sources exceed usage the
  grid supplies nothing, and the surplus is stated as going out. A table beside each arc carries
  the same figures. `GET /power-mix?circuitId=` provides the totals.
- Each device kind keeps one color everywhere. The palette was checked for color-vision separation
  and contrast on both dashboard surfaces.
- `prefers-reduced-motion` stops the ripples, dots and zoom. Labels and colors still give direction.

## Consequences

- The map broadcast carries one more number per home.
- The home diagram is live only. Replay shows ripples from recorded frames, not the diagram.
  Frames do hold every device's reading, but not its home or kind, so adding it means joining them
  to the run's registry and allowing home selection during replay.
