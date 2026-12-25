# 0089. Find due readings on several cores, and send without waiting for the slowest

Status: accepted, 2026-12-25

## Context

With `long-run` storage (0088) the simulator is the limit for 75,000 homes. Each simulated second it
checked every device on one core, looking each up by ID, then sent telemetry in groups of 16 where every
group waited for its slowest acknowledgement.

## Decision

- **Finding devices with something to send runs on several cores.** It only reads. Sending over the
  simulated link changes shared queues, so that stays on one core, in device order. The output is
  therefore the same at any thread count, which a test checks against a plain loop over every device
  with delays, losses and outages.
- **Devices are read by table and row** instead of by ID.
- **Up to 16 telemetry messages are in flight, and the next starts as soon as any one is acknowledged.**
  When one fails the others continue. The simulated second is still held, and a retry sends only what
  is missing. The clock message still follows all of a second's telemetry.

## Results

75,000 homes, as fast as possible, old and new runs alternating:

| Storage | Before | After | Collect | Publish |
| --- | --- | --- | --- | --- |
| `long-run` | 58.9x, 59.4x | 72.9x, 73.1x | 5.1 to 3.3 ms | 9.5 to 8.4 ms |
| `changes` | 35.3x | 37.4x | 6.4 to 4.0 ms | 12.8 to 9.8 ms |

A full `long-run` day goes from about 24 minutes to 20. `changes` gains little because the database is
still its limit. With 8, 16, 32 and 50 messages in flight `long-run` ran at 66x, 75x, 77x and 78x, so
16 stays.

## Not done

- **Preparing the next second while the last is sent.** It could gain more, but VPP commands could take
  effect a second later, and pausing, retries and checkpoints would be harder to get right.
