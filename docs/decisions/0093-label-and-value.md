# 0093. Status text is a label and a value, not a sentence

Status: accepted, 2026-12-25

## Context

Status was written in sentences, so finding one number meant reading all of them. The owner asked for
labels that can be found at a glance and carry the same information.

## Decision

- **Status is `Label: value`**, drawn by the `Readout` component in a `readouts` row. For example:
  `Sent to grid: 244.9 kW`, `VPP output: 200.0 kW`, `Active batteries: 50 of 133`,
  `Devices connected: 100% of 1,913 (−0)`.
- **One name per thing, everywhere.** "On a VPP call" replaces "under dispatch", and "Overloaded" replaces
  "constrained". Replies and problems use the same form: `Devices offline: 10 of 100`.
- **A label names exactly what is measured.** The city's surplus and the VPP's output are separate readouts,
  because most of a surplus can be solar.
- **Connected devices round down**, so 100% always means every device.
- Descriptions read aloud by screen readers stay sentences.

## Consequences

- New status text should be a `Readout`. A sentence needs a reason.
