# 0049. Scenarios and completed-step checkpoints

- **Status:** Accepted
- **Date:** 2026-12-12

Sim.Host loads a strict JSON scenario, using the existing synthetic or Spokane generators when
adoption is part of the scenario. The reference engine remains authoritative for completed
seconds. Wall pacing controls when the host requests the next step. The host publishes ClockState
with each scenario boundary. Scripted dispatch is ordered by its simulation second and command
ID, and the engine samples the weather once before region work. Scripted events reserve their
command IDs in the shared dispatch namespace. A branch checks any future scripted IDs against
the live commands retained in the checkpoint. Calendar offsets are fixed for the run and
derived from the scenario epoch and local UTC offset.

A versioned little-endian file records a completed boundary. It contains engine columns, active
battery dispatch and link state, meter integrals, report baselines, grid counters and transitions,
incoming live commands, and the sealed publication batch with its acknowledgement cursor.
The per-step occupant input buffers and publication diagnostics are reconstructed from simulation
state or the running process. Delayed observations with the same due second are delivered in
submission order so the queue can be reconstructed canonically. The format stores typed fields
and omits object addresses and wall-clock data.

A checksum detects truncation or accidental corruption. The writer flushes a sibling temporary
file and renames it over the previous checkpoint. Fingerprints bind a snapshot to the same
physical inputs and the same event history. The next step starts at T, so events scheduled for
T can be replaced in a branch. The file is intended for trusted simulation runs. The checksum
provides integrity against accidental changes. MQTT remains at least once across process loss,
including acknowledgements received after the saved file was written.

The [scenario guide](../scenarios.md) describes the inputs and restore workflow.
