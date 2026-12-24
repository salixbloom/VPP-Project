# 0053. Ingest storage, gap detection and backpressure (PLAN-phase2.md 2.1)

- **Status:** Accepted
- **Date:** 2026-12-19

## Context

Phase 0.6 built a throwaway MQTT subscriber (`TelemetrySubscriber` + `IngestState`) just to prove
sim → ingest wiring works end to end; its own header comment says Phase 2.x replaces it. 2.1 needs
the real thing: both telemetry (`TelemetryBatch`, operational) and meter (`MeterBatch`, settlement)
streams, written durably to TimescaleDB, with sequence-gap detection and backpressure that reports
lag instead of dropping data. Numbered 0053, not 0052, because 0052 is already claimed on the
unmerged `feature/phase-2-rules` branch and both branches will eventually merge into `develop`.

## Sequence semantics (from decision 0048, re-read before designing the detector)

Per circuit, both `TelemetryBatch.Sequence` and `MeterBatch.Sequence` increment on **every**
publish attempt — telemetry every simulated second, meters every five minutes — including empty
batches and periods where every device on the circuit is offline. So the detector's job is simple:
the next sequence for a circuit is always exactly `last + 1`. Anything else is one of three cases,
not a fuzzy "gap":

- `sequence == last + 1` → normal.
- `sequence > last + 1` → **gap**: `sequence - last - 1` batches never arrived (yet, or at all).
- `sequence <= last` → **duplicate** (`sequence == some already-seen value`) or **out-of-order**
  (a batch that is merely late, with `sequence` between the lowest and highest already seen).
  Telemetry/meters publish at QoS 1 with retry-on-original-sequence (0048), so a duplicate is a
  real possibility, not just a theoretical one.

Telemetry and meter sequences are independent per circuit (0048), so each stream gets its own
`GapDetector` instance per circuit id, not a shared one.

## Storage

Two hypertables, partitioned on **sim time**, not wall-clock arrival time — ingest can run at
faster-than-real-time and a replay must partition the same way a live run would:

```sql
CREATE TABLE device_readings (
    device_id INTEGER NOT NULL,
    circuit_id INTEGER NOT NULL,
    sim_time_seconds BIGINT NOT NULL,
    power_kw REAL NOT NULL,
    state_of_charge_fraction REAL NOT NULL,
    temperature_c REAL NOT NULL,
    is_heartbeat BOOLEAN NOT NULL,
    under_dispatch BOOLEAN NOT NULL,
    UNIQUE (device_id, sim_time_seconds)
);
SELECT create_hypertable('device_readings', by_range('sim_time_seconds', 3600));

CREATE TABLE meter_intervals (
    home_id INTEGER NOT NULL,
    circuit_id INTEGER NOT NULL,
    interval_start_seconds BIGINT NOT NULL,
    interval_duration_seconds INTEGER NOT NULL,
    import_kwh DOUBLE PRECISION NOT NULL,
    export_kwh DOUBLE PRECISION NOT NULL,
    UNIQUE (home_id, interval_start_seconds)
);
SELECT create_hypertable('meter_intervals', by_range('interval_start_seconds', 86400));
```

The unique keys are the data's own business key (one reading per device per instant; one
settlement interval per home per start time) rather than `(circuit, sequence)` — that makes a
retried duplicate delivery self-correcting for free via `ON CONFLICT DO NOTHING`, with no separate
dedup table.

**Verified against a real TimescaleDB 2.17.2 container** (`tests/Integration.Tests/IngestStorageTests.cs`),
not just documentation: `by_range` on an integer/bigint column with a plain numeric chunk interval
is accepted (TimescaleDB's docs cover this thinly - official examples are all timestamp columns -
so this was confirmed by running it, per `AGENTS.md`'s "never answer an API question from memory"
rule). One real failure surfaced and was fixed along the way: a test harness that gave each test
its own Postgres schema for isolation set `search_path` to *only* that schema, and
`by_range`/`create_hypertable` - which live in `public` - became unresolvable
("function by_range(unknown, integer) does not exist"). The fix is `search_path` carrying both the
test schema and `public`; the production schema in this file was never wrong; nothing in `TimescaleSchema.cs`
needed to change.

Created idempotently (`IF NOT EXISTS` / `if_not_exists => TRUE`) by the ingest host at
startup. No migration framework yet — one schema, one version, nothing to migrate between. Revisit
when a second schema version exists.

## Write path: batched upsert, not `COPY`

*Batch size and concurrency for telemetry are superseded by [0084](0084-concurrent-telemetry-writes.md).*

`INSERT ... SELECT * FROM unnest($1, $2, ...) ON CONFLICT DO NOTHING` in one round trip per flush,
not `COPY ... FROM STDIN BINARY`. `COPY` is faster but cannot express `ON CONFLICT`, which would
push deduplication onto a separate step. Per this plan's "simplest version first" rule: the
`unnest` upsert is simpler to reason about and test, and gets a correctness guarantee `COPY` does
not. Switch to `COPY` (with dedup done in the channel or a staging table) only if a `Load` test
shows `unnest` is the bottleneck at 1,000,000 homes — not measured yet; see
[PLAN-phase2.md](../../PLAN-phase2.md) 2.1.

## Pipeline and backpressure

One bounded `Channel<T>` per stream (readings, meter intervals — never mixed, per the plan's
"separate paths" requirement), capacity 50,000. The MQTT receive callback `await`s `WriteAsync`
rather than `TryWrite`: when a channel is full, that `await` is where the pipeline actually slows
down, which is what "reports lag rather than dropping data silently" means in practice — nothing is
dropped, the subscriber just stops accepting new broker messages until the writer catches up, and
an `ObservableGauge` reports the current channel depth so the slowdown is visible rather than only
inferred from rising end-to-end latency. A background `BatchWriter` drains each channel into the
`unnest` call above whenever it has 500 items or 200 ms have passed since the last flush, whichever
comes first.

## Testability

`ITelemetryStore` / `IMeterStore` interfaces separate the channel/gap-detection logic (pure,
Docker-free `Unit` and `Property` tests against an in-memory fake) from the real
`TimescaleTelemetryStore` / `TimescaleMeterStore` (`Integration` tests against the real
`TimescaleFixture`), per `AGENTS.md`'s Docker boundary rule.
