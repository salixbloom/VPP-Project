# Profile Sim.Host

Run a known scenario in Release mode with Mosquitto available. Record the city
size, engine, scenario seed, pacing and machine so the next capture can reproduce
the workload. Use speed 0 to measure capacity or speed 1 to measure steady
operation and publish lag at real-time pacing. [Scenario setup](scenarios.md)

Find the Sim.Host process and attach these .NET diagnostic tools to the same
process. Use versions compatible with the pinned runtime.

~~~bash
dotnet-trace ps
dotnet-counters monitor --process-id <PID> --refresh-interval 1 --counters SpokaneVpp.Sim,System.Runtime
dotnet-trace collect --process-id <PID> --duration 00:00:00:30 --profile dotnet-sampled-thread-time,dotnet-common -o sim-host.nettrace
dotnet-trace report sim-host.nettrace topN --number 20 --inclusive
~~~

[dotnet-counters reference](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-counters) · [dotnet-trace reference](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-trace)

| Metric | What to look for |
| --- | --- |
| `sim.tick.duration` | Wall time spent advancing each simulation tick, excluding collection and MQTT publication. |
| `sim.home.steps` | Household integrations. Plot the counter's rate for home-steps per wall second. Both live city engines meter every home per second. |
| `sim.events.processed` | Rate of event-engine occupancy, thermostat and EV control decisions. Battery energy integration is included in household work. |
| `sim.messages.published` | Rate of broker acknowledgements for city publications, including telemetry, meters, constraints, acknowledgements and clock. |
| `sim.publish.lag` | Wall time from sealing a tick's outbox until each broker acknowledgement. |
| `sim.publish.pending`, `sim.publish.oldest_pending` | Pending depth and age. Age grows during a broker stall and returns to zero when the batch drains. |

The simulator meter is exported through the existing OpenTelemetry pipeline.
The host's `/publish-lag` endpoint also reports backlog and maximum acknowledgement
age. Compare it with the tick histogram to determine whether time is spent advancing
the city or waiting for the broker. Check CPU and GC in the same capture.

For a repeatable burst check, run the Mosquitto integration case
`Citywide_dispatch_drains_all_acknowledgements_after_bounded_backpressure`.
It queues one simultaneous command per home across a 10,000-device synthetic city
and deliberately holds one send. The simulation stays at the sealed tick until
the broker acknowledges the complete outbox. [Benchmark commands and thresholds](../benchmarks/baselines/README.md)
