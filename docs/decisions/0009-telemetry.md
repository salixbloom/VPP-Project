# 0009. Report-by-exception plus heartbeat, batched per region

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

A million homes with several devices each, reporting every value every interval, is millions of
messages per interval - and most of those values have not meaningfully changed. But a subscriber must
still be able to rebuild device state, and to tell "unchanged" from "offline".

## Decision

- **Report by exception:** a device is reported when its value moves past a per-type threshold.
- **Plus a heartbeat:** every device is reported at least once per heartbeat interval regardless, so
  silence means a fault rather than stability.
- **Thresholds tighten under dispatch**, so a device being actively controlled is observed closely.
- **One `TelemetryBatch` per region per publish interval**, with per-region sequence numbers.
- **`MeterInterval` for every home every interval**, unconditionally - settlement cannot be
  report-by-exception.

## Consequences

- Message volume falls by a large factor in steady state and rises exactly when something is
  happening.
- A subscriber's view of a device is accurate only to within the threshold. That is a bounded,
  accepted error, and must be stated wherever telemetry feeds a calculation.
- Per-region sequence numbers let a subscriber detect loss without a global ordering bottleneck.
- Batching per region matches the parallel decomposition ([0006](0006-hierarchy.md)), so a worker
  builds its own batch with no cross-region coordination.
- Settlement is unaffected by thresholds, because meter intervals are always sent.

## Enforcement

`PLAN.md` 1.11 requires: property tests that a device is reported whenever it crosses its threshold
and at least once per heartbeat; that no device appears twice in a batch; that per-region sequence
numbers are gapless and increasing; a conservation test tying `MeterInterval` energy to the integral
of net load; and a reconstruction test proving a subscriber rebuilding state from batches tracks the
true state within the threshold at all times.
