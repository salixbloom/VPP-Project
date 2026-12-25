# 0087. Time every stage, and profile the whole system with one command

Status: accepted, 2026-12-24

## Context

Speed work needs to know which part of the pipeline is the limit. The simulator timed its ticks and
broker acknowledgements, but nothing timed ingest, the database or the dashboard, and each service
had to be inspected separately.

## Decision

- **Stage timers in every service.** `StageTimings` counts durations into bins at most an eighth apart.
  They are always on. A stage wraps a step, a message or a database write, never a single reading.
  Requests are timed by route automatically. `GET /profile` returns the totals since the process
  started, so two reads give any period and nothing needs resetting.
- **One command.** `benchmarks/Pipeline.Profiler` runs the AppHost, measures a period and prints the
  report. It warns if a service is not a Release build.
- The timers use wall-clock time only to measure. Nothing in the simulation reads them, so results
  stay deterministic.

These timers sit beside the OpenTelemetry metrics rather than in them: reading those needs a
collector, and the profiler has to run anywhere the AppHost does.

## First results

Development machine, plugged in, as fast as possible, 2026-12-24:

| Homes | Speed | Simulate | Collect | Publish | Wait for the VPP |
| --- | --- | --- | --- | --- | --- |
| 1,000 | 587x | 8% | 6% | 86% | 0% |
| 10,000 | 86x | 5% | 8% | 22% | 65% |
| 75,000 | 9.9x | 3% | 8% | 12% | 77% |

From 10,000 homes up, all 8 database writers are busy all the time. At 75,000 homes a 5,000-reading
insert takes 232 ms. In ten samples of the writers, 61% were computing, 13% waited for the same page,
10% to grow a table or index file, and 10% to write the log. The table's two indexes are nearly as
large as its data.
