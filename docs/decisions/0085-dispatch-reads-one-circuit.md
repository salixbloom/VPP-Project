# 0085. Calling one circuit reads only that circuit

Date: 2026-12-23

## Context

`POST /dispatch/pool/{circuit}` and the closed-loop driver both call one circuit at a time, but
`DispatchToPoolAsync` built every circuit's pool and kept one. A call timed in stages on the
development machine, for a 750-home circuit in a 75,000-home, 100-circuit city:

| Stage | Before | After |
|---|---|---|
| Build the pool | 11-26 ms | 0.4-0.7 ms |
| Split the target and check enrollment | 0.2-0.6 ms | 0.6-0.9 ms (unchanged code) |
| Publish 750 commands | 18-20 ms | 22-23 ms (unchanged code) |

## Decision

- **`PoolingEngine.BuildPool(circuit)` reads one circuit** through the registry's existing
  circuit and home lookups. `BuildPools` still serves views that need the whole city, and both share
  the code that judges a pool.
- **Members stay in device-ID order.** Equal devices are called in that order, so a different one
  would call different homes. An equivalence test compares the two for every circuit.
- **Publishing stays one message per command.** Each costs about 20-30 microseconds, nearly all of it
  the network write. Four connections, or starting all sends together, were no faster. Packing
  several commands into one message would be, but it changes the wire contract and what a device
  receives, to save about 20 ms per 750 homes.

## The load test

`Five_live_dashboards_preserve_ingest_and_acknowledged_dispatch_throughput` timed publication from the
median of five bursts of 10-17 ms. Unchanged `develop` scored 68%, 75% and 103% against its 70% floor.
It now divides all commands by all sending time over 50 bursts (about 6,000 commands), after an
unrecorded warm-up so first-use compilation does not slow only the baseline. The 70% floor is unchanged.

Three alternating runs each, commands a second with five dashboards open over the baseline:

| | Dashboards open | Share of baseline |
|---|---|---|
| `develop` | 16,057-19,093 | 103%, 105%, 111% |
| 0084 and this record | 17,689-20,453 | 101%, 105%, 116% |

Neither change slows sending. In this small city a pool is quick to build, so the runs
overlap and show no clear gain either.
