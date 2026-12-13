# 0046. Rated grid loading and constraint transitions

- **Status:** Accepted
- **Date:** 2026-12-12

## Decision

The Phase 1.7 `grid.csv` sidecar supplies one positive kW rating per transformer, circuit
and substation. The loader checks IDs, parents and child ranges against the binary city.
IDs are one-based and follow city order. The CSV's `design_kw` remains planning metadata.

Step 8 observes the grid once after the deterministic roll-up. Loading is the magnitude
of signed net kW divided by nameplate kW, so both import and export can overload an asset.
Exactly 100% is allowed. The sampled load applies to the completed step. Overload duration
accumulates in whole simulated seconds and converts to minutes for reporting. Each level
tracks its own loading. A circuit's own nameplate governs its constraint flag.

An initially healthy circuit emits its first event when it exceeds its rating. The event
timestamp is the end of the completed step and its cumulative minutes include that step.
The circuit clears its flag when it returns to or below the rating. Persistent states generate
no new events. Concurrent changes are emitted in ascending circuit-ID order.

## Running a rated city

Set `SIM_CITY_PATH` to the Phase 1.7 `spokane.city` file and leave `grid.csv` beside it. Run
`dotnet run --project src/Sim.Host` with the existing `MQTT_BROKER_HOST` and `MQTT_BROKER_PORT`
settings. The rated mode advances one simulated second per tick and publishes
`GridConstraint` messages on `sim/{circuit}/constraints`. With no configured city, the
existing Phase 0 telemetry stub runs. Phase 1.12 owns scenario and clock configuration.

The host waits for each MQTT QoS 1 acknowledgement before stepping again. Its step-and-send
operation can resume at the first unacknowledged message. A publish error surfaced to the
host stops the rated run. Messages are unretained, and broker redelivery can repeat a packet.
The wire schema and topics use the existing contract.

These are synthetic active-power ratings. Phase 1.9 uses the radial topology and net kW
to calculate loading. Voltage and reactive power are outside this model. Phase 1.7 uses an 80%
target for sizing. The operational overload threshold is 100%.

## Verification

`Sim.Grid.Tests` drives hand-built and seeded load traces through all three levels.
`Sim.Core.Tests` checks that the observation runs once after aggregation. `Sim.Host.Tests`
checks transition payloads and a partial send failure. `Integration.Tests` covers real
Mosquitto delivery of both circuit edges. Sim.Grid measured 98.07% line coverage, 90.62%
branch coverage and a 94.74% Stryker mutation score. The gates are 85% for each coverage
metric and 75% for mutation.
The full local coverage script passed all five gates, and the mutation script passed for
both Sim.Core (77.42%) and Sim.Grid (94.74%).

The local verification also ran the full 97,446-home Spokane binary through `Sim.Host`
and Mosquitto. With its shipped ratings, the first two default steps stayed at or below circuit
limits. To exercise the wire path at city scale, a temporary copy of the sidecar lowered
circuit 90's rating from 10,000 kW to 334.48157 kW, between those two step loads. With
the city binary unchanged, the host published entry at simulated second 1 and clear
at second 2. Both messages reported 1/60 cumulative overload-minute. The original
generated package retains its sizing ratings.
