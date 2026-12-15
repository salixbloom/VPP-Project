# Phase 1 acceptance checks

Use the pinned host SDK and Docker Desktop's Linux engine. Generate the Spokane
inputs with the [data guide](../data/README.md). Set `VPP_VALIDATION_CACHE` to
the absolute path to the normalized cache if it lives in another checkout.

## Full-size broker runs

~~~bash
bash scripts/check-phase-one-broker.sh smoke
bash scripts/check-phase-one-broker.sh million
bash scripts/check-phase-one-broker.sh week
~~~

The week case advances the reference engine with one-second physics for 604,800
seconds on the calibrated 97,446-home city and its ratings. It replays normalized
KGEG weather from the seven days beginning June 24, 2021 at midnight Pacific,
including the June 29 heat peak. The smoke uses the same city and starts at the
same timestamp. [National Weather Service annual Spokane climate summary](https://forecast.weather.gov/product.php?format=CI&glossary=0&issuedby=GEG&product=CLA&site=IWX&version=12)

The million-home case uses the default event engine and runs a full five-minute
meter interval on a 2,000-circuit synthetic city. It checks a 15-second maximum
broker acknowledgement budget and verifies a drained outbox. The budget is
for an unpaced run against a local broker. It leaves headroom for the initial
telemetry sweep and the settlement burst at second 300.

Both cases use the host's normal send path and a real Mosquitto subscriber. The
checks require every clock tick, each household's ordered meter interval, and
ordered valid device telemetry from the first and last circuits. The publisher
awaits the broker acknowledgement of every outgoing MQTT publication. Each
case saves its scenario, progress and final result under
`artifacts/phase-1-acceptance`. A progress file logs completed tick boundaries.
The week also saves a restorable snapshot every simulated hour after the subscriber
validates the matching clock and meter messages. Rerunning the same case resumes
from the latest verified snapshot when the result is incomplete. On WSL, set
`VPP_ACCEPTANCE_OUTPUT` on its native Linux filesystem for fast, durable snapshot
flushes. A final result requires a complete run.

## Model, reproducibility and historical checks

~~~bash
dotnet test SpokaneVpp.sln --configuration Release
bash scripts/check-spokane-equivalence.sh
bash scripts/validate-demand.sh
dotnet tool restore
bash scripts/coverage.sh artifacts/coverage
bash scripts/mutation.sh
~~~

The solution exercises the analytical, property and energy-balance tests for
the physical models. Thread-count comparisons exercise the city engines and
checkpoint replay. Golden fixtures remain subject to the existing explicit
regeneration process. The hosted build enforces both line and branch coverage.
The mutation script enforces the configured break threshold for each model
assembly.

## Recorded acceptance results

The audit used the integrated Phase 1 baseline at `78cbc9b`. The broker runs
used the pinned .NET 11.0.100 Linux SDK on Ubuntu 24.04 under WSL, with Mosquitto
TCP_NODELAY enabled. The reference week resumed from a verified hour-one snapshot
after moving checkpoint storage onto the native Linux filesystem.

| PLAN criterion | Result |
| --- | --- |
| Full Spokane reference week | 604,800 simulated seconds, 97,446 homes, 172 circuits, 42.2 °C peak, and 104,977,152 broker acknowledgements. The subscriber verified 196,451,136 household meter intervals and 1,209,600 telemetry batches from the two sampled circuits. |
| Physical-model tests | The Docker-free suite passed 547 tests, with one intentionally disabled golden-regeneration helper. New balance tests covered EV charging, appliance load, and the coupled HVAC and building envelope. |
| Reproducibility | Reference thread counts 1, 2, 4 and the available CPU count agreed. Snapshot replay and golden checks passed. The MQTT checkpoint test also passed across two broker sessions. |
| Event engine equivalence | All 15 checkpoints matched exactly over 1,200 seconds on the rated Spokane city, using one reference worker and four event workers. |
| Avista EIA-930 validation | All six checks passed. June 2021 correlation was 0.516 and median daily peak error was 2 hours. January 2024 reached 0.906 and 1 hour. The seasonal ratio was 1.719, and annual demand was 16,767.84 kWh per home. |
| Million-home publication | The event engine simulated 300 seconds in 46.33 wall seconds and delivered one meter interval per home. Peak acknowledgement lag was 0.515 seconds against the 15-second limit, with zero messages pending. |
| Coverage and mutation | Local and hosted line and branch coverage cleared the 85% gate for both modules. Core reached 95.74% line / 89.03% branch and Grid reached 98.56% / 88.46%. Local Stryker scored Core 80.40% and Grid 94.40% against the unchanged 75% gate on the integrated tree. |

The initial Windows-forwarded million-home attempt exceeded the acknowledgement
budget on its first tick. The final measurements used the native Linux broker
path. The week verified broker publication and independent subscription. All
three Aspire application-stack end-to-end tests and all ten Docker integration
tests now pass in a **single combined run** - the combination CI's `docker-tests`
job actually uses - verified twice at 13 of 13.

Those "initial local timeouts" were a real defect, not environment noise, and are
fixed. `MqttRoundTripTests` guarded two drain loops with a single `CancelAfter`
spanning the whole drain: 45 s for 10,000 acknowledgements. That is a throughput
assertion disguised as a liveness guard. The dispatch-burst case passed alone in
27 s and failed at 45 s whenever the Aspire suite ran alongside it and competed
for Docker - reproducibly, twice, with nothing about the behaviour under test
changed. Both loops now re-arm an idle budget after every message, so a drain may
take as long as the host needs while a genuine stall still fails within one
budget. Verified by probe: swallowing a single acknowledgement mid-drain fails at
the budget rather than hanging.
[Hosted coverage and build](https://github.com/salixbloom/VPP-Project/actions/runs/49228143778)

The PLAN still records partial work for parallel-step allocations in 1.2 and
ResStock appliance profiles in 1.4.
