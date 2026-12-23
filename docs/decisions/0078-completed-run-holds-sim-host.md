# 0078. A completed run holds Sim.Host open behind the dashboard

## Context

The 1,000-home dashboard test city runs for 2,400 simulated seconds. At t=2400 the dashboard
stopped updating and ignored every command. Two separate faults combined:

1. `TelemetryPublisher` called `StopApplication()` when the scenario reached `durationSeconds`.
   That is the documented behavior for a scripted run, but Sim.Host also serves the dashboard's
   `/control/*`, `/published` and `/publish-lag` endpoints, so they went away with it.
2. Aspire's proxy keeps accepting connections for a process that has exited. The dashboard's
   requests therefore hung until `HttpClient`'s default 100-second timeout. A probe against the
   unfixed code clicked a speed button after the run ended and saw no feedback within 120 seconds.

Any scenario was affected at its own duration. 2,400 is not special.

## Decision

- `SIM_HOLD_WHEN_COMPLETE=true` keeps Sim.Host serving after its scenario completes. AppHost always
  sets it. Unset, a standalone Sim.Host still exits when done, as `docs/scenarios.md` describes.
- `GET /control` reports `completedAtSeconds` (-1 while the run can advance). Control commands sent
  to a completed run return 409, since accepting one that can never take effect would mislead.
- The dashboard shows a run-complete notice above every tab and disables the simulation controls.
- The dashboard's `sim-host` client times out after 5 seconds, and control status is polled in its
  own loop. A Sim.Host that is really gone now yields "Command failed" and does not hold up the
  other views. The ingest and market clients keep the default because their queries can be slow.

## Consequences

- A run still ends at its duration. Extending a live run is not supported: scripted weather,
  dispatch and grid signals are validated against the duration when the scenario loads.
- Under AppHost, Sim.Host exiting now always means a fault, not a finished scenario.
