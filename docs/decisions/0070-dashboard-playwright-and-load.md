# 0070. Building the Playwright and Load tests decision 0069 deferred

Status: Accepted
Date: 2026-12-20

## Context

Decision 0069 deferred Phase 4's Playwright tests ("the map renders 100,000 homes and stays
responsive"; "replay and controls work") and its `Load` test ("several open dashboards don't slow
ingest or dispatch"), reasoning that both needed the full Aspire stack plus a live browser driver
and calling that disproportionate at the time. Asked to pick this back up, building them surfaced
three real problems worth recording - none of them about the dashboard's own logic, all about the
test infrastructure needed to exercise it for real.

## Decision

**New test project `Dashboard.E2E.Tests`, using `Microsoft.Playwright` (the .NET package, not
Node/Playwright) and `Microsoft.AspNetCore.SignalR.Client`.** Consistent with `AGENTS.md`'s
toolchain policy - "Never install non-.NET system packages on the host" - a Node/npm toolchain for
one test suite would be exactly the kind of parallel ecosystem that policy exists to avoid.
`Microsoft.Playwright`'s browser binaries are fetched by a `playwright.ps1` script the package
writes next to the built test assembly (`pwsh`, preinstalled on GitHub-hosted runners, needs no
extra host tooling either).

**A real, reproducible bug, found by building the test, not guessed: a Blazor Server circuit
never ran under `DistributedApplicationTestingBuilder`'s default environment.** Confirmed
directly - `Home.razor`'s status stayed "unknown" forever while every backend answered its own
HTTP endpoint correctly when queried directly, and the page's own `Blazor-Configuration` comment
read `"environmentName":"Production"`. Forcing `ASPNETCORE_ENVIRONMENT=Development` for the
`dashboard` resource specifically (`InteractiveAppHostFixture`, a copy of
`EndToEnd.Tests.AppHostFixture` with that one addition) fixed it; `AppHostFixture` itself is left
untouched because its own tests only ever read plain HTTP endpoints, never a live interactive
page, so they never hit this. The exact mechanism inside Blazor Server remains unconfirmed - what
is confirmed is the symptom, the fix, and that normal `dotnet run --project src/AppHost` is
unaffected (Aspire's own default environment there has always been Development).

**A second real finding: clicking a button before the circuit is interactive does nothing, and
nothing ever replays it.** The static prerendered markup accepts clicks that look identical to a
user, but nothing is listening yet - `OpenDashboardAsync` now waits for the first real `Status`
("Running") before returning, which both proves the circuit is live and makes every test's first
action meaningful rather than a click into the void. This is what the comms-outage test's own
persistent "unknown" status was - not the environment bug once that was fixed, but this one,
caught the same way: by checking the real backend's state directly after the click and seeing it
genuinely unchanged, rather than trusting that a completed `ClickAsync()` call means a server-side
effect happened.

**A third finding, Playwright-specific: passing 100,000 points as one structured argument (or one
large JSON string) to `Page.EvaluateAsync` produced an empty array on the JS side often enough to
matter - not always, which is what made it look like a timing issue at first rather than a size
one.** The fix removes the data transfer entirely: the test passes only the point count (one
integer) and the page builds its own 100,000-point snapshot from it, using the same formula. This
is not a weaker test - the thing actually under test is the WebGL renderer's behavior at that
scale, which is identical either way, and a single integer argument has no practical marshaling
ceiling to hit.

**`Dashboard.E2E.Tests` disables its own collection parallelism
(`[assembly: Parallelization(Mode = ParallelMode.None)]`).** Every collection in this assembly is
heavy - a full isolated Aspire stack, a real browser, sometimes both - and running two
concurrently starves the other for CPU: observed directly, the 100,000-point render test (which
needs no Aspire stack at all) came back empty exactly once, only when all three collections ran at
the same time. This is the same category of problem `ci.yml` already names for EndToEnd vs.
Integration (PR #34's cross-assembly CPU contention), applied within one assembly instead of
across two. `ci.yml`'s `docker-tests` job now installs Chromium and runs
`--filter-trait "Category=Playwright" --filter-trait "Category=Load"` as one more sequential step
after Integration - safe to combine into one invocation precisely because the assembly-level
`ParallelMode.None` already serializes everything inside it.

**Map responsiveness is tested via the renderer's own test hooks
(`window.__fleetMapRenderForTest`/`__fleetMapPointCountForTest`), against a standalone `Dashboard`
process with no Aspire stack at all.** `StandaloneDashboardFixture` runs the real built
`Dashboard.dll` with placeholder, unreachable `services:*:http:0` values - `BackendClient`
tolerates every backend being unreachable per call (decision 0069), so the process starts and
serves its real page with no backend running behind it. This is still the right design, reaffirmed
rather than reconsidered: PLAN's own Phase 4/Phase 5 split puts "does the map stay responsive at
100,000 points" in Phase 4 and "can the real pipeline produce 100,000 homes of live data" in
Phase 5's scale runs - conflating them would mean this test could not exist until Phase 5 does.

**Replay and controls, and the `Load` comparison, both run against `InteractiveAppHostFixture`'s
real, isolated Aspire stack - genuinely exercising the full stub pipeline**, including real
`SimControlState` round trips through actual HTTP and a real SignalR hub connection count. The
`Load` test's comparison (ingest throughput with five open dashboard `HubConnection`s vs. without)
is real wall-clock measurement used as a throughput comparison, the same category `AGENTS.md`
already accepts for `Sim.Benchmarks`'s `Performance` tests - not a correctness proof standing in
for sim logic, which is what that file's "no wall-clock time in tests" rule actually guards
against.

## Consequences

- PLAN-phase2.md's Phase 4 is now complete with no remaining gaps; its own "done when" checklist
  reflects this.
- The Blazor-Server-circuit-needs-Development-under-the-testing-builder finding is scoped to this
  one fixture. If a future test ever needs the SAME stack with Production behavior specifically
  (there is no known reason to), that would need its own fixture variant, not a change here.
- `Dashboard.E2E.Tests`'s sequential-by-design collections make it slower to run as a whole than it
  would be with parallelism - accepted deliberately, the same trade `ci.yml` already makes for
  EndToEnd vs. Integration.

**Update 2026-12-27:** the `HubConnection` load test and its SignalR client package are gone. `DispatchLoadTests` makes the same ingest comparison with five real dashboard pages.
