using Xunit.Sdk;
using Xunit.v3;

// Integration.Tests' two collections ("mosquitto", "timescale") each start their own Docker
// containers, plus several tests start an additional ad-hoc TimescaleFixture inline. Running
// collections in parallel (xunit's default) means several Testcontainers startups compete for
// the CI runner's CPU and the Docker daemon at once - observed on PR #34 (2026-12-19) as the
// first Mosquitto-dependent test(s) timing out at exactly 30s even after EndToEnd and
// Integration were split into separate CI steps, because the contention was never between those
// two steps alone - it is between this assembly's own collections. Disabling parallelization
// here trades wall-clock time (these tests already accept being slow - real containers) for
// removing the contention outright, rather than guessing at a timeout that happens to be wide
// enough for whatever runner this lands on.
[assembly: Parallelization(Mode = ParallelMode.None)]
