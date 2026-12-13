# 0047. Simulated device communications and dispatch

- **Status:** Accepted
- **Date:** 2026-12-12

## Device links

A scenario creates a DeviceCommunications instance over its SimState and attaches it to the
ReferenceEngine. It can assign a DeviceLinkProfile and sorted outage windows per device ID.
The default is an ideal link. Use the same scenario seed for the engine and the device link.

Latency is uniform over an inclusive span of whole simulated seconds. Each command,
acknowledgement and reading has its own loss and latency draw on the CommsFault Philox stream.
The coordinates use the device ID, frame direction and kind, simulation time, and the full
command ID for command traffic. Draw results are independent of thread visitation order.

An outage occupies a half-open interval. Commands and readings attempted offline or due for
delivery offline are lost. An acknowledgement waiting to send stays queued until the device
returns, then incurs the ordinary transmission loss and latency. An acknowledgement already
in flight is lost if it arrives offline. A command delivered before an outage can operate
locally while the device is offline.

CaptureReading samples the device at the engine's current simulation time. GetReading returns
the latest delivered sample with its original timestamp, and classifies it as missing, fresh or
stale against the caller's age limit. Older arrivals leave newer samples in place. Phase 1.11
owns selection, batching and publishing of those readings.

## Command execution

Receive attempts to send well-formed commands with globally unique nonzero IDs at the current
simulation boundary. A transmission lost before device receipt can be retried with the same ID.
An ID is suppressed while its transmission is pending or after the device receives it, including
when the acknowledgement is lost. Call the link between one-second engine steps.
Commands run no earlier than their requested start or delivery. Late delivery uses only the
remaining part of the original window. Simultaneous commands are decided in ascending ID
order. The latest accepted decision supersedes the previous target for that battery.

Battery setpoints run through the existing nameplate and stored-energy limits. The admission
check uses the entire remaining window for a conservative energy limit. A finite ramp caps
targets in the requested direction. A replacement that lowers the magnitude of current power
must be reachable by the end of the window, and the energy check includes power above the
target while ramping down. A replacement that fails either check leaves the previous command
in effect. Accepted power is the target, and the meter records the actual ramped and physically
limited power at each step. The ramp is
applied before integration and also governs the hand-back to local control. Physical energy
limits can curtail power immediately. The vendor charge threshold rejects export below the
configured fraction and permits recharging.

The battery model supplies a signed setpoint actuator. Other enrolled models return an
event-limit rejection until their device-specific dispatch control is wired. Unenrolled
devices return the contractual enrollment rejection. Phase 3 owns dispatch policy and the
VPP-side MQTT request path. The Phase 1.10 engine interface carries the fields needed by the
existing DispatchCommand and DispatchAck wire messages. Acknowledgement time records delivery
in simulation seconds, including vendor delay and link time.

The command queue and readout advance serially at step boundaries. Region workers own their
devices' ramps and leave the existing roll-up order intact. Queues reserve acknowledgement
space as commands are submitted. The deduplication set retains delivered command IDs for the run.

## Verification

The 22 targeted tests cover the command and telemetry link, one- and two-way latency and loss,
a two-hour outage, stale and reordered readings, late acknowledgements, enrollment and
charge-threshold rejection, ramp limits, and thread-count determinism. The saved 97,446-home
Spokane city exercised an enrolled battery across a simulated outage. It reached 1.5 kW,
acknowledged at second 8, and ramped back when its dispatch ended. The audited run also
acknowledged a same-ID retry at second 19. A 64-battery serial
BenchmarkDotNet short run with active commands measured zero managed bytes per step.

The audited Release suite passed 393 tests with one deliberate skip. The local Sim.Core gate
measured 95.75% line coverage, 91.49% branch coverage and an 81.86% mutation score.
