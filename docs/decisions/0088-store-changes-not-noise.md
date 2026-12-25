# 0088. Store changes, not noise, and keep long runs small

Status: accepted, 2026-12-24

## Context

Decision 0087 showed the database limiting every city of 10,000 homes or more. The 75,000-home city
stored about 17,000 readings per simulated second, or 1.5 billion a day.

Devices already report by exception (0048), but base load defeats it. Its power gets new random noise
of up to 15% every second, and the 0.10 kW threshold is fixed. In ten minutes of a 10,000-home run, the
third of devices that are base load sent 84% of the readings, one every 3 to 10 seconds.

## Decision

**The VPP still receives every reading.** Only what reaches `device_readings` changes, set by
`TELEMETRY_STORAGE`:

| Mode | Kept |
| --- | --- |
| `changes` (default) | Everything, except base load within 36% or 0.10 kW of its last stored value, which is stored once a minute |
| `all` | Every reading, as before |
| `long-run` | The same as `changes` for one home in 100, plus every reading of a device under a VPP call or on a constrained circuit |

36% is just past the widest gap two noisy readings of one steady load can have (1.15 / 0.85). A
device the registry does not know yet is always stored. Every home keeps its five-minute
`meter_intervals` in every mode, so a long run needs no new summary table. Settlement uses those and
is unaffected.

## Results

Development machine, plugged in, as fast as possible:

| Homes | `all` | `changes` | `long-run` |
| --- | --- | --- | --- |
| 1,000 | 587x | 707x | |
| 10,000 | 86x | 234x | 273x |
| 75,000 | 10.5x | 28-33x | 51x |

A whole 10,000-home day took about 6 minutes and 5.0 GB in `changes`. At the measured rates, a
75,000-home day needs about 45 minutes and 38 GB in `changes`, or 28 minutes and 3 GB in `long-run`.

## Also tried, at 75,000 homes in `changes`

| Change | Speed, each run | Outcome |
| --- | --- | --- |
| None (8 writers) | 32.1x, 31.8x, 28.5x | |
| 4 writers | 27.8x, 29.1x | Slower |
| 2 writers | 21.6x, 19.6x | Much slower |
| `synchronous_commit = off` | 31.2x, 34.2x | Within the noise, so not worth losing data in a crash |
| No time index | 32.5x, 35.3x | About 10% faster, but replay reads by time |

- **Binary `COPY`** was no faster through a staging table when 0084 measured it.
- **Compression** shrank an hour of 10,000 homes from 191 to 27 MB, but took 15 s, as long as that hour
  takes to simulate. The database is thrown away with each run, so it is not turned on.
- **Dropping old chunks** would erase history that replay can still ask for, so nothing is dropped.

## Consequences

- Stored base load can be up to 36% (or 0.10 kW) off for up to a minute. Energy still comes from meters.
- After a restart, a `long-run` VPP relearns most devices from their next report, within a simulated minute.
- In `long-run`, device history covers only sampled homes and events. Recorded dashboard frames are complete.
- The limit is now collecting and publishing readings in the simulator, about 20 ms per simulated second.
