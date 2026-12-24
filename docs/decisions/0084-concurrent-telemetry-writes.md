# 0084. Write telemetry in larger batches, several at once

Date: 2026-12-23

## Context

A run waits for the VPP (decision 0083), so ingest sets the top speed of a large city. The
75,000-home scenario sends about 17,000 readings per simulated second and ran at about 2x.

Each stage was timed alone on the development machine. Decoding, fleet state and queueing could keep
up with about 106x. Writing to TimescaleDB, 500 rows at a time and one batch at a time, managed
38,000-42,000 rows a second, or about 2.4x.

| Write | Rows a second |
|---|---|
| 500 rows, one at a time (before) | 38,000 |
| 5,000 rows, one at a time | 53,000 |
| 5,000 rows, two at once | 98,000 |
| 5,000 rows, four at once | 154,000-165,000 |
| four at once, without the time index | 184,000 |
| four at once, no time index, `COPY` through a staging table | 181,000 |
| **5,000 rows, eight at once** | **228,000** |

## Decision

- **Telemetry is written up to 5,000 rows at a time, eight batches at once.** One reader still fills
  the batches and starts each write. It waits when eight are running, so backpressure works as before.
- **Rows are written in device and time order.** A redelivered message can put one reading in two
  batches. Two writes adding the same readings in different orders deadlock, which a test reproduces.
- **`COPY` stays out.** Decision 0053 left it open in case `unnest` became the limit. It was no
  faster than the upsert in the same setup, and needs a staging table.
- **The time index stays.** TimescaleDB adds it by default, and history queries filter on time.
- Meter intervals keep one write of 500 rows at a time. They are about 1% of the rows.

## Consequences

Measured with the whole system running, and no batches lost. Runs vary by a few
tens of percent on this machine:

| City | Asked | One write | Four writes | Eight writes |
|---|---|---|---|---|
| 75,000 homes | 10x | 2x | 8-9x | 8x |
| 75,000 homes | 20x or more | 2x | 6-9x | 11x |
| 1,000 homes | unpaced | 382x | 586x | 459x |

- Batches can now finish out of order. For a moment the newest second may be stored before an earlier
  one, and a crash can lose up to eight batches instead of one, besides whatever was still queued.
- A failed write still stops the service.
- The database is probably still the limit for a large city. The development machine had under 400 MB of memory
  free during the 75,000-home run, so a machine with more may go faster.
