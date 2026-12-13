# 0048. City telemetry, meter intervals and publish lag

- **Status:** Accepted
- **Date:** 2026-12-12

## Sampling and reporting

The host selects reports after the completed one-second reference step, including the device
link's delivery boundary. Each circuit emits a TelemetryBatch every simulated second, including
empty batches. Each batch includes at most one reading per device, in stable city-table order.
The batch timestamp is the end of the interval. A delayed reading keeps its original sample time.
Dispatch on a reading describes the completed interval that produced its metered power.

The first sample establishes a baseline. Subsequent device reports compare against the last
reading put on the simulated link. The normal change thresholds are 0.10 kW for base load and
thermostatic equipment, 0.15 kW for batteries and EV chargers, and 0.20 kW for PV. The charge
threshold is 0.01 of capacity and the temperature threshold is 0.25 °C. A change strictly above
a threshold triggers a report. A heartbeat is due after 60 seconds, or 15 seconds under dispatch.
Dispatch uses a quarter of each threshold and a dispatch flag change itself triggers a report.
These are simulator defaults. They have no calibration against vendor telemetry.

Immediate failures leave the report eligible for another transmission on the next tick. Samples
lost later in flight can leave the subscriber's value stale until a later report or heartbeat.
The reconstruction bound applies at completed sampling boundaries with an ideal device link and
timely broker delivery. Timestamp age remains meaningful under link faults and broker delay.
Per-circuit batch sequences include every attempted publication interval, even when all devices
on that circuit are offline.

## Metering and transport

Metering independently integrates the engine's signed net load every second into separate double
precision import and export totals. Each five-minute boundary emits a MeterBatch per circuit
with an interval for every home, including zero-load homes. Meter messages have independent
per-circuit sequences. Device loss, delay, and suppression leave settlement energy intact.

The host retains one completed step's output until each MQTT QoS 1 acknowledgement succeeds.
It allows up to sixteen independent circuit telemetry publishes in flight. Meter, constraint and
dispatch acknowledgement sends stay ordered. On a recoverable publish failure, it retries only
unconfirmed messages with their original payload and sequence. The host advances simulation time
only after draining that output. Broker-level QoS 1
redelivery can repeat a packet, so consumers can deduplicate telemetry and meters by topic and
sequence. The in-memory backlog survives a recoverable connection failure within the running
host. Shutdown logs any unacknowledged messages. Durable recovery belongs with scenarios and
snapshots in Phase 1.12. Buffer rental covers the asynchronous publish through broker acknowledgement.

The local /publish-lag endpoint shows pending messages, the age of the oldest pending message,
and the last and maximum seal-to-acknowledgement duration in host seconds. All durations use
monotonic host time. Sampling, link delays, and metering use simulation time.

## Running a city

Set SIM_CITY_PATH to a city binary and run the existing Sim.Host entry point. The host loads
the sibling grid.csv when present. Set SIM_GRID_PATH to explicitly select and require a ratings
file. MQTT_BROKER_HOST and MQTT_BROKER_PORT configure the existing broker connection. A host with
no city configured runs the Phase 0 telemetry fixture.

The city host subscribes to the existing vpp/dispatch/{circuit} topics and publishes decisions
to sim/{circuit}/acks. It checks the circuit against the device registry and applies commands at
simulation boundaries. The MQTT subscription skips retained replays and preserves the retain
flag on live traffic. Retained, malformed and misrouted commands received by the host are
logged and ignored. The publish diagnostics snapshot keeps the sequence and trace identifiers
from the same acknowledged batch. Battery
setpoint execution and simulated link fault behavior are defined by decision 0047. Link profiles
can be configured through the simulation API. Scenario-file configuration belongs to Phase 1.12.

## Verification

The audited Release suite passed 424 tests with one deliberate golden-file regeneration skip.
Regression tests reproduced the MQTT broker stripping the retain flag from live dispatches
and the diagnostics endpoint retaining an old trace after an untraced publish. The corrected
suite covers both retained replay and live traffic, as well as the diagnostics snapshot.
All five local coverage gates passed. Sim.Core and Sim.Grid passed mutation at 82.64% and
94.74%, respectively. BenchmarkDotNet measured zero managed bytes per serial reference
step. Publisher and transport work runs outside that benchmark.

The Docker integration held a real Mosquitto PUBACK on the publisher's receive path at the
first settlement boundary. The simulated time stayed at second 300 and the diagnostics showed
four pending messages aged seven seconds on the test clock. Releasing the acknowledgement
delivered all 602 telemetry batches and both meter batches in sequence without replay.

The normal Sim.Host used the saved Spokane city and its Phase 1.9 ratings through a
complete five-minute interval with Mosquitto. The subscriber verified 262,078 initial
device readings, 51,600 gapless telemetry batches, 172 meter batches, and 97,446 unique
home intervals. The runtime acknowledged a battery command at simulated second 4,
reported its dispatch entry and clear, and exposed the live publish-lag endpoint.
