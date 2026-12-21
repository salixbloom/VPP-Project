# 0074. Close the Phase 0.2 CI deferrals

Status: Accepted
Date: 2026-12-20
Supersedes: [0028](0028-phase-0-2-deferrals.md)

All six entries in the earlier CI deferral table now have executable workflows.
The integrated head `ce5c86b` passed the build/format/test/coverage job, Docker
integration and browser/end-to-end job, and benchmark smoke including its
allocation and throughput checks and artifact upload in
[CI run 50689207387](https://github.com/salixbloom/VPP-Project/actions/runs/50689207387).
The [Phase 1 nightly run 49474678554](https://github.com/salixbloom/VPP-Project/actions/runs/49474678554)
passed the full test, benchmark, and mutation jobs and uploaded their reports.
The proto workflow ran on the market contract change in PR #40.

The latest inspected nightly run [50640555849](https://github.com/salixbloom/VPP-Project/actions/runs/50640555849)
passed the full suite and benchmarks. Its mutation runner received a shutdown
signal (exit 143) after beginning the Core mutant run; no score or mutation
artifact was produced. The configured mutation threshold stays at 75%.

The remaining Phase 0.7 test-builder deferral was already resolved by
`PLAN.md` 0.7 and its corresponding tests.

During this follow-up the push-tier test log exposed three broker-backed
`ClosedLoop` tests running under a Docker-free filter. They now also carry the
`Integration` trait, which routes them to the Docker job while retaining their
domain category. The two broker-free Oracle tests stay in the push tier.
