# 0075. Dashboard circuit exploration and weather controls

Status: Accepted
Date: 2026-12-21

## Context and decision

The city overview is useful for fleet-wide status. Operators also need to inspect
individual registered homes and exercise the city's response to changing weather.
The live map uses the circuit and home IDs distributed with the registered city. Selecting a
circuit fits its synthetic bounds and limits the rendered points to that circuit. Wheel and
button zoom, pointer panning and home selection operate on those registered points. The Fleet
tab uses a circuit-filtered home projection while exploring. Its searchable, paginated list
and detail panel share the map selection. Registry replacement builds the home and circuit
lookups once, allowing drill-down without rescanning every device on every detail request.
Load source remains explicit, using either a completed meter interval or a device estimate.

A configured city accepts a temperature offset from -30 to +30 °C, a sunlight multiplier
from zero to one, and a duration from 1 to 86,400 simulated seconds. The next simulation
boundary applies the latest queued adjustment. A subsequent adjustment replaces the active one,
and clearing or expiration restores the original weather source. Weather status reports the
sample from the simulation clock. These controls use the same weather source in both engines.
Checkpoint version 3 persists the offset and multiplier alongside the existing event interval.
Versions 1 and 2 remain readable, with version 2's active event restored as a +8 °C heat spike.

The dashboard supports the existing paced range from 0.1x to 100x and exposes unpaced
execution for configured cities. The checked-in 75,000-home scenario retains its default
unpaced setting. Interactive browser acceptance uses the same synthetic configuration at 1x
initial speed so it remains available for commands.

## Consequences and enforcement

The map and detail panel display their own simulation timestamps because each polls
independently. The spatial layout remains deterministic and synthetic. The new registry
lookups increase registry storage and reduce repeated work when selecting a circuit or home.
The Docker-free tests cover meter and device projections, selection paging, weather
validation, sampling, expiration and checkpoint restoration on both engines. Playwright
exercises the actual dashboard controls, circuit and home selection, and replay through the
isolated AppHost.

The 75,000-home browser acceptance passed with all 75,000 homes metered by sim second 333.
Its circuit explorer displayed all 1,500 homes on the selected circuit, linked the selected
home to the list and meter/device panel, and exercised custom weather and clearing, zoom,
map reset and stored-reading replay. The same acceptance passed on the validated Spokane
city, with all 97,446 homes metered by sim second 328 and 547 homes in the selected circuit.
Both runs used actual MQTT, TimescaleDB and SignalR services. Evidence is in the local
`artifacts/dashboard-interaction/browser-75k.log`, `browser-spokane.log`,
`explorer-75k.png` and `explorer-spokane.png`.
