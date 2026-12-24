# 0081. The dashboard opens on what an operator needs first

Date: 2026-12-23

## Context

The map filled the first screen. Whether the VPP was delivering, and whether anything was wrong, took
scrolling and several tabs to find out. Times were raw sim seconds. A service that stopped answering
looked the same as nothing happening.

## Decision

- **A status bar on every tab** gives the city's local time, pace, outdoor temperature, what the VPP
  is doing, and either "All good" or the problem in words: a silent service, stalled or missing
  readings, an overloaded circuit, a call falling short or refused. A call gets 180 seconds to ramp up
  before a shortfall counts, and up to 2% of devices may be late without an alarm.
- **Overview is the default tab:** the current or next call, available battery power, charge, use,
  earnings, a chart of the day, the power gauges and the calls. The device list stays under Fleet.
- **The day chart** stacks supply by source under a line for city use, and shades past and coming VPP
  calls. The strip above it shows day and night from the clock; it is decorative, not weather.
- **Calls** are listed active first, then upcoming, then most recent. Less-used figures open per call.
- **The map docks beside the view** and grows when a circuit, home or replay is open. In the city view,
  homes the VPP has called ripple (since decision 0086, pulse in place), for cities up to 20,000 homes.
- **Local time** comes from the scenario through `GET /control` (`localStart`). Runs without a scenario
  still show sim seconds. Fahrenheit appears only as a display of the Celsius value.
- **`CityMonitor` polls once for all viewers** and keeps the run's power history in memory, thinned to
  at most 1,440 samples. It rests three times as long as each poll took, so a very large city is not
  polled constantly.
- **Readings up to 60 sim seconds ahead of the clock count as live.** They can arrive before the clock
  message for their own second. Dropping them caused false alarms, and dips in the forecast and in
  market candidates.
- The VPP's color is now cyan instead of the gray it shared with "Other". It passes the color-vision
  and contrast checks in the order the gauges and chart use.
- **Motion** stops for `prefers-reduced-motion` and when the browser has no graphics card. Drawn by the
  processor, the animated page managed about one frame a second; on an integrated GPU, 30 to 50.

## Consequences

- The power history restarts with the dashboard process, and is not part of replay.
- "Available battery power" is what enrolled batteries could hold for five minutes. It includes power a
  current call is already using.
- Supply is known for the city, not per call, so a shortfall is not attributed to a circuit when several
  calls overlap.
