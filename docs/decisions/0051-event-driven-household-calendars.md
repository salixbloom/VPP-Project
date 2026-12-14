# 0051. Schedule device deadlines and preserve one-second meter boundaries

Date: 2026-12-13

Spokane has 97,446 generated homes and each has a noisy appliance device. Its
reference draw changes each second, including when thermostats and vehicles do
nothing. Preserve those meter samples and their signed load, especially when a
battery's self-consumption uses the instantaneous net draw as its input.
Schedule control work independently of meter integration. A region owns its
household queue and its device rows. City reductions retain the reference
engine's fixed order.

When a complete household is unchanged, the engine can jump to its next
schedule or broadcast. For a home with a constant controller output and moving
indoor temperature, an exponential error envelope bounds the effect of each
float rounding. This gives a safe wakeup time before control can change. At a
wake or checkpoint the engine materializes the temperature with the same
rounded recurrence. On Spokane's metered path, the calendar avoids recomputing
occupancy and expensive equipment decisions while visits for meters continue.
Occupancy deadlines cover arrivals, departures, and midnight vacation changes.
The HVAC forecast
solves the RC exponential up to the thermostat limit or the heat pump's
backup droop threshold. At each meter boundary, the rounded thermostat state
guards against a crossing that occurs earlier than the continuous forecast.
Temperature still advances with the reference's one-second rounded recurrence.
A bulk weather invalidation expires the thermal forecasts whenever outdoor
temperature changes. The real weather trace advertises flat intervals and
continues sampling each second during interpolation.

EV forecasts are bounded by departure, arrival, midnight, and the last
full-power second before charging need limits output. Battery forecasts bound
the earliest reserve or full condition at either nameplate limit, including
float storage rounding. The final integration keeps the reference energy
clamps. Water-heater draws and appliance noise stay on their one-second path.
Whole-house event runs update transformer totals by deltas and periodically
recompute them. The metered path keeps the ordered reference reductions.

Grid broadcasts are timestamped complete input states. A dispatch target is
signed kW per enrolled battery. Frequency deviation is a dimensionless
fraction of nominal frequency. The configured gain adds draw above nominal and
reduces it below nominal. At the same boundary, an admitted device-specific
command or its live ramp can override the broadcast baseline. Existing battery
nameplate and energy limits apply. Sim.Host defaults to the event engine and
retains the one-second publishing cadence. A JSON scenario can select the
reference engine explicitly. Resuming a checkpoint reconstructs
all deadlines. Applied broadcasts belong to the checkpoint event history.

Nightly compares the entire state at 15 boundaries across 1,200 simulated
seconds, with the verified 97,446-home Spokane city, weather transitions,
dispatch and frequency changes, and batteries seeded near reserve, mid-charge,
and near full. It exercises scheduled controls and checks their work counters.
Small properties compare every metered boundary across fixed seeds. These
results support equivalence for the tested scenarios. The remaining metering
and water-heater work and the resulting speedup belong to the Phase 1.15 scale
benchmarks.

[Reference step size](0004-step-sizes.md) · [Reference step order](0039-step-order-and-determinism.md)
