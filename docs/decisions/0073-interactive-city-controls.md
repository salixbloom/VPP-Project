# 0073. Interactive city controls and simulated heat spikes

Status: Accepted
Date: 2026-12-20

## Context and decision

The initial control implementation only affected the telemetry stub.
Configured city runs now honor pause/resume and pacing changes at sim-step
boundaries. They retain the scenario's initial speed (including unpaced runs)
until an operator changes it. The city clock reports the speed used at each
step. During an injected operational comms outage the simulation advances
while telemetry and clock publications are suppressed, and incoming live
dispatch commands are ignored. Meter intervals and grid safety publications
continue through the reliable outbox. Intentional suppressions never increment
broker-acknowledgement metrics.

An operator can request a synthetic +8 °C heat spike lasting 3,600 simulated
seconds in a configured city. The request is applied at a simulation boundary.
The hosted reference and event engines sample the same overlay at each
communication-bound step, without changes to either physics kernel.
Checkpoint version 2 records the injection's start and end seconds, and the
reader continues to support version 1. The stub has no thermal physics and
reports heat-spike control unavailable.

Pause, pacing and operational communications settings are live host controls.
Loading a checkpoint begins with its scenario's configured pace and an open
communications link; the restored physical heat-spike interval is retained.

AppHost passes configured scenario, city path, grid path, rules profile, and
dispatch schedule settings to its respective services. Its default remains
the two-home telemetry stub.

## Verification

Analytical and checkpoint replay tests exercise the one-hour boundary and
both engines. The operational outage test verifies the clock advances, the
meter interval is delivered, and publication resumes at the next step without
an outstanding acknowledgement. A configured-city Playwright test exercises
the real dashboard and can use the cached Spokane city by setting
`VPP_DASHBOARD_CITY_PATH`.
