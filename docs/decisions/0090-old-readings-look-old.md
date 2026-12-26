# 0090. Show old readings as old, and warn before a call falls short

Status: accepted, 2026-12-25

## Context

A review of the dashboard as control-room software found it clear in normal running and misleading when
something was wrong. With both services stopped it still offered "1,036 kW" to call on. The day chart
joined the points on either side of an outage. It said "All good" minutes before a 900 kW call on a
circuit that could supply under half of that.

The review drew on ISA's public article on high-performance HMI and published guidance for power control
rooms. ISA-101 itself is a paid standard that was not read, so nothing here claims to comply with it.

## Decision

- **Old readings look old.** During an outage, or when the simulator or VPP service is silent or readings
  stop, a notice gives the time of the last reading, figures turn gray, the VPP card gets a dashed border,
  and wording changes to "last seen" and "last known". Replay is exempt: its frames are complete.
- **Nothing moves when the city does not.** Ripples, pulses and flow dots hold still while paused, finished
  or without readings. A pause also gets an outlined label beside the clock.
- **The chart leaves outages blank**, hatched and marked "No data". `CityMonitor` marks the first reading
  after an outage it saw, because spacing alone cannot tell an outage from a fast run. It then waits up to
  120 sim seconds for devices to report again, since totals are too low until they do.
- **A call its circuit cannot meet is flagged up to an hour ahead**, in amber with a ◆, when the circuit
  can supply under 90% of the target. Red with a ⚠ stays for things already wrong, and comes first.
- **A call running short looks short** on the VPP card and in the lists of calls, by the rule the status
  bar already used.
- **Clouds are darker**, so homes under them stand out: about 4:1 for the blue and green homes instead of
  2.6:1 (calculated, at full sun and full cloud).

## Consequences

- What a circuit can supply is measured over five minutes, so a long call can still run short unannounced.
- With several calls running, all are marked short together: supply is measured for the city, not per call.
- Still to do from the review: alert start times and acknowledgement, a larger map with less text above
  it, one meaning per color, and a confirmation before starting a test outage.
