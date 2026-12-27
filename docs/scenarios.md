# Run and restore a scenario

Set SIM_SCENARIO_PATH to a JSON file and start Sim.Host with its usual Mosquitto configuration.
The host runs the requested number of simulated seconds, publishes telemetry, meters, constraints
and the completed time on sim/clock, and stops after the final output is acknowledged. An unset
scenario path leaves the existing SIM_CITY_PATH and stub modes available.

Set SIM_HOLD_WHEN_COMPLETE=true to keep the host serving its status endpoints after the run
completes. AppHost sets this so the dashboard stays usable. The run itself does not advance
past durationSeconds, and control commands return 409 from then on.

~~~powershell
$env:SIM_SCENARIO_PATH = (Resolve-Path -LiteralPath scenario.json).Path
dotnet run --project src/Sim.Host
~~~

`scenarios/medium-city-75k.json` is a checked-in default sized for exploring the dashboard
against something larger than the two-home stub: a 75,000-home synthetic city on real Spokane
parcels (50 circuits, up to 30 homes per transformer), one
simulated day starting at 16:00 Spokane summer time, unpaced (`speed: 0`) so the run and its
replay window are ready as fast as the host can publish. It uses the default adoption rates
(5% battery, 10% EV charger, 15% solar, 30% heat pump, 40% water heater, 50% enrollment of
eligible devices) rather than hand-copied numbers, so it tracks `AdoptionRates.Default` if that
ever changes.

`scenarios/dashboard-summer-day-1k.json` and `scenarios/dashboard-winter-day-1k.json` run the
1,000-home test city through 24 hours from 05:00 local, so lights, heating, cooling and hot water go
through their daily cycles. Start one with `./scripts/run-dashboard-test.ps1 -Day Summer` or
`-Day Winter`. The VPP makes hour-long calls from 07:00 to 09:00 and 17:00 to 21:00. They run at 60x
if the machine and the VPP can keep up ([decision 0083](decisions/0083-pacing-and-backlog.md)).

`scenarios/worst-case.json` is Spokane's record hot day, from midnight to midnight: 77 °F (25 °C) at the start,
100 °F at noon, 111 °F (43.9 °C) at 16:00 and 87 °F at the end, under a clear sky with up to 900 W/m². The city
has 15,000 homes, and emergency maintenance at a power plant leaves 2.5 kW per home. Solar panels heat up and lose
up to 28% of their output ([decision 0095](decisions/0095-panel-heat-and-the-worst-case-day.md)). Start it with
`./scripts/run-dashboard-test.ps1 -Day WorstCase`. The VPP reads
`scenarios/worst-case-notice.json`, charges its batteries overnight and plans its own calls. Homes lose power if a
circuit stays over its limit ([decision 0096](decisions/0096-prepare-for-a-tight-day.md)). In every scenario each home
has its own water heater setting, heat loss and starting temperature
([decision 0097](decisions/0097-no-two-water-heaters-alike.md)).

Use UTF-8 JSON with the field names shown below. Relative paths are relative to the scenario file.
This example creates a synthetic city with an enrolled battery at every home.

~~~json
{
  "startUtc": "2021-06-29T23:00:00Z",
  "durationSeconds": 300,
  "utcOffsetSeconds": -25200,
  "seed": 21,
  "runId": 1,
  "speed": 0,
  "initialBatterySocFraction": 0.8,
  "syntheticCity": {
    "homeCount": 8,
    "circuitCount": 1,
    "transformersPerCircuit": 1,
    "homesPerTransformer": 8,
    "adoption": { "battery": 1, "enrollment": 1, "solarPv": 0 }
  },
  "weather": { "outdoorC": 25, "irradianceWPerM2": 500 },
  "dispatch": [
    { "commandId": 1, "deviceId": 9, "atSeconds": 25, "durationSeconds": 60, "setpointKw": 2 }
  ],
  "snapshots": { "path": "latest.snapshot", "everySeconds": 120 }
}
~~~

- startUtc is a UTC timestamp with whole seconds. utcOffsetSeconds is a fixed local offset and
  defaults to −28,800 for Spokane standard time. Choose −25,200 for a Spokane summer run. For
  example, 23:00 UTC with the summer offset starts the household clock at 16:00. A run uses one
  offset throughout.
- initialBatterySocFraction is the starting stored energy for every battery as a fraction of its
  capacity (0–1). Omit it to retain the original empty starting state. For an immediate
  dispatch study, specify an initial charge above the reserve floor.
- speed controls pacing. Use 0 for as fast as the host can publish, 1 for real time, or a multiplier
  between 0.001 and 1,000. Publication backpressure can make the achieved speed slower. The host
  publishes the completed clock on one-second simulation boundaries. atSeconds is the start of a
  simulated interval. A dispatch is submitted to the device link then, so simulated link delay or
  loss can affect delivery.
  Scripted commands reserve their IDs for the run. Use distinct IDs for live MQTT dispatch.
- Select cityPath for a saved city, spokaneCity for generation from normalized Spokane inputs, or
  syntheticCity for seeded synthetic generation. With none selected, the standard small synthetic
  city is generated. Set syntheticCity.placement to spokaneParcels to put each home on a different
  randomly chosen residential parcel in Spokane, up to 83,384 homes, with circuits grown outward from
  central homes ([decision 0086](decisions/0086-homes-on-parcels.md)). Circuits then differ in size and
  get the transformers they need, so transformersPerCircuit must be left out. The default, grid,
  spaces homes evenly. An explicit gridPath loads a rating sidecar. A saved city also auto-loads a
  sibling grid.csv. Spokane generation uses its computed ratings by default.
- To generate Spokane, use an object such as
  {"dataDirectory":"data/cache/spokane","adoption":{"battery":0.1,"solarPv":0.2}} as spokaneCity.
  Adoption values are fractions from 0 through 1. Supported keys are battery, evCharger, solarPv,
  waterHeater, and enrollment. The synthetic city also accepts heatPump. Spokane derives HVAC
  from its calibrated stock. For a saved city, its binary already fixes adoption.
- To load historical weather, use weather.historicalDirectory pointing to the normalized weather
  CSVs. They must cover the entire set of step start times. The weather object can also contain
  overrides, for example [{"atSeconds":180,"kind":"wildfireSmokeWeek"}]. Supported kinds are
  heatDome, arcticColdSnap, and wildfireSmokeWeek. Omitting historical weather uses configurable
  constants, with defaults of 10 °C and zero irradiance.
- For a repeating day instead, use weather.daily, for example
  {"lowC":15,"highC":33,"peakIrradianceWPerM2":900,"sunriseHour":5,"sunsetHour":20.75}. It is
  coolest at 05:00 local time and hottest at 16:00, and accepts the same overrides.
  For another shape, replace lowC and highC with temperatures, a list from hour 0 to hour 24 such as
  [{"hour":0,"outdoorC":25},{"hour":16,"outdoorC":44},{"hour":24,"outdoorC":30}].
- Set solarPanelsHeat to true to have solar panels heat up in the sun and lose output. It is off by default.
- Set syntheticCity.gridKwPerHome to limit the grid to that many kW per home. It cannot be combined with gridPath.
- Set powerCuts to true to cut power to some homes for an hour when a circuit stays over its limit for five
  minutes. It needs a grid limit and is off by default.
- To add clouds, use weather.sky, for example
  [{"atSeconds":0,"kind":"clear"},{"atSeconds":21600,"kind":"brokenCloud"}]. Kinds, as a share of the
  irradiance above: clear (100%), thinCloud (85-95%, steady), brokenCloud (0-100%, differing from home
  to home as shadows pass), and overcast by severity: overcastLow (20-45%), overcastMedium (10-25%)
  and overcastHigh (5-10%). Each new sky moves in over 300 seconds; one at zero is
  there from the start. Without it the sky is clear. It cannot be combined with historicalDirectory,
  whose measured sunlight already includes clouds. A branch may change skies at or after its checkpoint.

## Continue or branch

Set snapshots.restorePath to a saved file. You can continue writing a rolling checkpoint by
specifying path and everySeconds as well. Each checkpoint is the completed state at time T, before
publication of that boundary. It includes the output payloads for T, so a resumed run can send
them before computing the next interval. MQTT delivery is at least once. A broker acknowledgement
received after the last saved file can cause an output to be repeated on restart. Consumers can
use each circuit's sequence number to identify a replay within the same run.

The saved file verifies the city, grid ratings, epoch, local offset, seed, initial battery charge, baseline weather, and
script events earlier than T. To branch, keep those inputs and change a dispatch or weather
override at or after T. The branch may choose a new runId, duration, speed, and checkpoint path.
Use an isolated broker or independent subscribers when comparing runs that use the same topics.
Live MQTT traffic received after the checkpoint can be supplied again if it is needed for replay.
A branch must use fresh IDs for any new scripted commands if the checkpoint already tracks the
IDs in its live command queue or device link.

See [the checkpoint decision](decisions/0049-scenarios-and-checkpoints.md) for the binary format
and publication boundary.


## Select an engine and schedule grid broadcasts

Sim.Host uses `eventDriven` when the scenario omits `engine` or the city is loaded through
`SIM_CITY_PATH`. Set `"engine": "reference"` in a scenario to use the one-second reference
engine for comparison. Grid signals work with either engine.

~~~json
{
  "startUtc": "2024-01-14T00:50:00Z",
  "durationSeconds": 900,
  "cityPath": "data/cache/spokane-city/spokane.city",
  "frequencyGainKw": 100,
  "gridSignals": [
    { "atSeconds": 180, "batteryTargetKw": -1.25 },
    { "atSeconds": 300, "batteryTargetKw": -1.25, "frequencyDeviation": 0.004 },
    { "atSeconds": 540 }
  ]
}
~~~

Each signal replaces the previous grid inputs at the start of its second. Times must be
unique and within the run. `batteryTargetKw` is signed power per enrolled battery. Omitting
it selects self-consumption as the baseline. `frequencyDeviation` defaults to zero and is
relative to nominal frequency. A gain of 100 kW and deviation of 0.004 add 0.4 kW to each
enrolled battery's request before its limits. Live device commands keep their existing
precedence and ramp. Checkpoint branches can change future broadcasts.

Generate the pinned Spokane package as documented in the [data guide](../data/README.md),
then run `bash scripts/check-spokane-equivalence.sh` from the repository root. It compares
complete checkpoints and writes controller counts to
`artifacts/event-driven/full-city/spokane-equivalence.json`. GitHub's nightly job runs the
same comparison.
