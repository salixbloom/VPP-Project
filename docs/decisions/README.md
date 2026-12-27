# Decision records

One file per decision. Numbered sequentially, never renumbered, never deleted - a decision that
stops being true is **superseded** by a new record, and the old one is marked as such with a link.
This mirrors the supersede-don't-rewrite rule in `.agent/CONTINUITY.md`.

`PLAN.md` 0.3 requires records for the project's conventions. This directory also back-fills the
toolchain and process decisions taken while building Phase 0, because those are the ones a new
contributor would otherwise have to reverse-engineer from config files.

## Index

### Conventions (PLAN.md 0.3)

| # | Decision |
|---|---|
| [0001](0001-sign-convention.md) | Positive kW means drawing from the grid |
| [0002](0002-units.md) | kW, kWh and degrees Celsius only |
| [0003](0003-sim-time.md) | Sim time is `long` seconds since a fixed epoch |
| [0004](0004-step-sizes.md) | 1 s device physics, 5 min market and meter intervals |
| [0005](0005-ids.md) | `uint` IDs in messages, metadata in a registry |
| [0006](0006-hierarchy.md) | device to home to transformer to circuit to substation |
| [0007](0007-number-types.md) | `float` for state, `double` for accumulators |
| [0008](0008-randomness.md) | Counter-based RNG, not sequential streams |
| [0009](0009-telemetry.md) | Report-by-exception plus heartbeat, batched per region |

### Toolchain and process (back-filled)

| # | Decision |
|---|---|
| [0010](0010-agents-md-ownership.md) | A VPP-specific `AGENTS.md` replaces the inherited one |
| [0011](0011-toolchain-policy.md) | .NET runs on the host, everything else in a container |
| [0012](0012-docker-boundary.md) | Core test categories must never require Docker |
| [0013](0013-target-framework-and-sdk-pin.md) | `net11.0`, SDK pinned to 11.0.100 |
| [0014](0014-analyzer-level.md) | `AnalysisLevel` is `latest-all` |
| [0015](0015-test-framework.md) | xUnit v3 on Microsoft.Testing.Platform, no VSTest |
| [0016](0016-coverage-tooling.md) | Coverage via `coverlet.console` as a pinned local tool |
| [0017](0017-snapshot-testing.md) | Verify, under the publisher's SmallRevenue exemption |
| [0018](0018-line-endings.md) | LF everywhere, snapshots exempt from normalisation |
| [0019](0019-solution-file-format.md) | Legacy `.sln`, projects added flat |
| [0020](0020-package-management.md) | Central package management with committed lock files |
| [0021](0021-assembly-markers.md) | An `AssemblyMarker` type per source project |
| [0022](0022-vpp-contracts-only.md) | ~~`Vpp.*` may reference only `Contracts`~~ (superseded by 0033) |
| [0023](0023-branching-and-merges.md) | `feature/**` to `develop` (squash) to `main` |
| [0024](0024-ci-tiering.md) | CI tiers, trait filters and the exit-code-8 problem |
| [0025](0025-commit-authorship.md) | Commits authored with the ID-based GitHub noreply address |
| [0026](0026-invariant-globalization.md) | `InvariantGlobalization` is enabled |
| [0027](0027-ci-host.md) | GitHub is the CI host; GitLab is abandoned in place |
| [0028](0028-phase-0-2-deferrals.md) | Four `PLAN.md` 0.2 items are deliberately deferred |
| [0029](0029-benchmarkdotnet-prerelease.md) | BenchmarkDotNet must be 0.16.0-preview.2 on .NET 11 |
| [0030](0030-protobuf-contracts.md) | Protobuf contracts: Google.Protobuf, proto3, versioned package |
| [0031](0031-sim-time-provider.md) | Sim time: a message-following provider, a wall-clock driver |
| [0032](0032-aspire-on-net11.md) | Aspire 17 runs on the .NET 11 SDK; no side-by-side install |
| [0033](0033-servicedefaults-carve-out.md) | `Vpp.*` may also reference `ServiceDefaults` (supersedes 0022) |
| [0034](0034-mqtt-trace-propagation.md) | Trace context over MQTT: explicit, with a named propagator |
| [0035](0035-aspire-17-orchestration.md) | Aspire 17: path-based projects, declared endpoints, no data volume |
| [0036](0036-test-city-builder-deferred.md) | `TestCityBuilder` and domain generators wait for Phase 1.1 |
| [0037](0037-mutation-and-coverage-gates.md) | Mutation and coverage gates: measured thresholds, MTP runner |
| [0038](0038-city-generation.md) | City generation: pinned hash, authoritative home count, model in `Sim.Core` |
| [0039](0039-step-order-and-determinism.md) | The step order, and how determinism survives parallelism |
| [0044](0044-household-occupancy.md) | Household occupancy and sessions |
| [0045](0045-weather-sampling.md) | Sampling Spokane weather |
| [0046](0046-rated-grid-loading.md) | Rated grid loading and constraint transitions |
| [0047](0047-device-communications.md) | Device link faults, dispatch admission, ramp and acknowledgement timing |
| [0048](0048-telemetry-publisher.md) | Device reports, settlement intervals and broker backpressure |
| [0049](0049-scenarios-and-checkpoints.md) | Scenario pacing, event branching and completed-step checkpoints |
| [0050](0050-spokane-thermostat-profiles.md) | Households use ResStock thermostat profiles in Spokane |
| [0051](0051-event-driven-household-calendars.md) | Scheduled device deadlines with one-second metering |
| [0052](0052-enacted-baaja-2108.md) | Encode Section 2108 as enacted, not as drafted |
| [0071](0071-dashboard-circuit-and-browser-assets.md) | Interactive dashboard startup, readiness and browser assets |
| [0072](0072-live-registry-and-home-map.md) | Publish city registry and display one point per home |
| [0073](0073-interactive-city-controls.md) | Interactive city controls and heat spikes with checkpoint replay |
| [0074](0074-ci-deferrals-closed.md) | Close the Phase 0.2 CI deferrals |
| [0075](0075-dashboard-exploration-and-weather-controls.md) | Dashboard circuit exploration and weather controls |
| [0076](0076-live-dashboard-views.md) | Live event, forecast and capacity settlement views |
| [0077](0077-recorded-dashboard-and-live-market.md) | Recorded dashboard projections and live market calls |
| [0078](0078-completed-run-holds-sim-host.md) | A completed run holds Sim.Host open behind the dashboard |
| [0079](0079-live-power-flow-views.md) | Live power flow in the sector and home views |
| [0080](0080-household-daily-cycles.md) | Lights, thermostats and hot water follow the time of day and weather |
| [0081](0081-operator-overview.md) | The dashboard opens on what an operator needs first |
| [0082](0082-sky-conditions.md) | Clouds dim each home's sunlight as they pass |
| [0083](0083-pacing-and-backlog.md) | Hold the requested speed, and wait for a VPP that is behind |
| [0084](0084-concurrent-telemetry-writes.md) | Write telemetry in larger batches, several at once |
| [0085](0085-dispatch-reads-one-circuit.md) | Calling one circuit reads only that circuit |
| [0086](0086-homes-on-parcels.md) | Put homes on real Spokane parcels and grow circuits around them |
| [0087](0087-stage-timings.md) | Time every stage, and profile the whole system with one command |
| [0088](0088-store-changes-not-noise.md) | Store changes, not noise, and keep long runs small |
| [0089](0089-faster-collect-and-send.md) | Find due readings on several cores, and send without waiting for the slowest |
| [0090](0090-old-readings-look-old.md) | Show old readings as old, and warn before a call falls short |
| [0091](0091-control-desk-look.md) | The dashboard looks like a utility control desk |
| [0092](0092-day-theme.md) | A day theme, chosen in Settings |
| [0093](0093-label-and-value.md) | Status text is a label and a value, not a sentence |
| [0094](0094-real-ground.md) | Draw real terrain and plot borders under homes on real plots |
| [0095](0095-panel-heat-and-the-worst-case-day.md) | Heat solar panels in the sun, and add a worst-case day |
| [0096](0096-prepare-for-a-tight-day.md) | Prepare for a tight day, pay for batteries properly, and cut power when it is not enough |
| [0097](0097-no-two-water-heaters-alike.md) | No two water heaters alike, and no promises beyond the batteries |
| [0098](0098-slow-tests-stay-out-of-mutation-testing.md) | Slow whole-city tests stay out of mutation testing |
| [0099](0099-no-simulation-clock.md) | Remove the simulation clock nothing runs on |
| [0100](0100-projects-hold-what-runs.md) | Keep only running code in `src`, and define shared settlement names once |

## Adding a record

Copy [`0000-template.md`](0000-template.md), take the next number, add a row above. Keep it short:
the decision and *why*, plus what it costs. If a record changes a rule in `AGENTS.md` or `PLAN.md`,
update that file in the same commit.
