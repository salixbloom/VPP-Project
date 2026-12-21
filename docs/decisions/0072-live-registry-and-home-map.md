# 0072. Live registry and household map

Status: Accepted
Date: 2026-12-20

## Context and decision

The ingest service received device readings, but the registry subscriber had
never been sent device or home metadata by either Sim.Host mode. Pooling and
eligibility require that information. Both paths now publish a retained QoS 1
registry before telemetry. The city registry uses the loaded topology, device
IDs, nameplate limits, and enrollment columns. Battery reserve comes from the
same default as the physical model. The simulator has no owner event-duration
or count caps in the city file, so the registry uses the existing unlimited
sentinel. A reconnect republishes the static city roster.

The default stub has two registered homes with one battery and one solar device.
Its clock advances alongside its telemetry. The SpokaneToday profile has no
wholesale pool; a nonempty map does not imply a pool is qualified.

A full-city replay exposed that HTTP readiness alone allowed simulation to start
before ingest had subscribed; the first seconds had no stored rows. AppHost
now waits for ingest's six granted QoS 1 subscriptions before starting Sim.Host.
The stub also publishes telemetry at QoS 1. Replay discovers the actual durable
time range and starts with a short window within it. The read surface distinguishes
an empty window from a failed query.

The map consumes a new ingest projection `GET /home-map`. It contains one row
per registered home, including homes without readings. Circuit and home ranks
give each home a stable synthetic position. The projection uses the latest
completed meter interval for measured import minus export in kW. Before a meter
interval arrives it shows the sum of fresh reported device power, identified as
an estimate. Homes without either reading remain unknown. Dispatch status comes
from the devices' recorded dispatch flags, and stress from the circuit constraint
tracker. The map offers separate coloring modes for these fields.

The map poller uses one request and one broadcast stream, independent of the
number of tabs or connected dashboards. Sorting and grouping avoid the previous
per-device linear search for a sibling's position. Meter samples are kept in
memory from arrivals in the current host session; a cold start shows estimates
until its first completed metering interval.

The Events view distinguishes allocated setpoints from acknowledgements.
Ingest retains each command's device decision and accepted kW by command ID.
Missing replies remain unknown, duplicate replies do not increase accepted
power, and rejected commands contribute zero. Metered event delivery still
requires the live settlement integration.

## Verification

The integration tests that publish retained registries use isolated class-level
brokers. A late subscriber starts only after telemetry publication has been
observed. The configured-city test checks actual registry homes, device
enrollment, circuit parents, and reserve metadata. A projection test covers
multiple devices per home, missing readings, and a measured interval overriding
device estimates. The browser tests verify the live map and its always-visible
position across tabs.
