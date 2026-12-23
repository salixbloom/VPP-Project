# 0083. Hold the requested speed, and wait for a VPP that is behind

Date: 2026-12-23

## Context

The simulator computes every simulated second and then waits. Two things went wrong at higher speeds.

- **Runs were slower than asked.** Each wait was timed from the start of its own step, so whatever the
  operating system overslept was lost. Windows wakes sleepers on a tick of about 15.6 ms, close to the
  16.7 ms a step has at 60x. A live 1,000-home run asked for 60x and got 35x while its steps took
  about 1 ms.
- **Runs faster than the VPP lost readings.** Mosquitto queues 1,000 messages for a slow subscriber by
  default and drops the rest. The simulator only waited for the broker, never for the VPP.

## Decision

**Pacing.** `StepPacer` waits until each step is due on a running schedule. A late step shortens the
next waits. A new schedule starts when the speed changes, after a pause, and when the run is more than
500 ms late, so a machine that cannot keep up runs flat out instead of rushing later.

**Backlog.** The VPP publishes the simulated time it has processed on `vpp/progress`, separately for
telemetry and meters, whenever it changes and at least every second. `VppBacklog` holds the next step
while the VPP is too far behind:

- The allowed lead is about half the broker's queue shared between the circuits, and at most 30
  simulated seconds. At 50 circuits it is 9 seconds.
- Nothing waits for a VPP that has never reported, has been silent for 5 seconds, or is not receiving
  a stream. Runs without a VPP behave as before.
- If progress stops for 5 seconds, one step goes ahead, so one lost message cannot stop a run.
- The Controls tab says when a run is slowed for this reason.

`vpp/progress` is flow control for the simulation, not a modelled link. Real devices cannot run ahead
of the clock, and a simulated communications outage does not cut it.

Every simulated second is still computed. Only when it runs has changed.

## Consequences

Measured on the development machine with the whole system running, over 12 s at each speed:

| City | Asked | Before | After | Batches lost, before | after |
|---|---|---|---|---|---|
| 1,000 homes | 60x | 35x | 60x | 0 | 0 |
| 1,000 homes | 100x | not measured | 100x | not measured | 0 |
| 1,000 homes | unpaced | 739x | 382x | 5,289 of 21,097 | 0 |
| 75,000 homes | 2x | 2x | 2x | 0 | 0 |
| 75,000 homes | 10x | 10x | 2x | 503 of 2,247 | 0 |
| 75,000 homes | 60x | 56x | 2x | 22,412 of 26,862 | 0 |

"Before" is the original waiting for the 60x row, and the new pacing without the backlog wait below it.

- **A large city now runs at the speed of the VPP**, about 2x here, instead of faster with readings
  missing. The 75,000-home scenario sends about 17,000 readings per simulated second. Writing 10,000
  rows at a time instead of 500 raised ingest by roughly half in a trial, so database writes are part
  of that limit but not all of it. Raising it is separate work.
- Above about 500 circuits a single second can fill half the queue, so the lead no longer guarantees
  room. The broker's queue should grow with a city of that size.
