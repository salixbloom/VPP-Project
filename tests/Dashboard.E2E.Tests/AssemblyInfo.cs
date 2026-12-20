using Xunit.Sdk;
using Xunit.v3;

// Every collection in this assembly is heavy by nature - a full, isolated Aspire stack (Mosquitto,
// TimescaleDB, four processes) or a real headless browser, sometimes both. Running two of them
// concurrently starves the other for CPU on a constrained runner: observed directly - every test
// here passes reliably alone, but MapResponsivenessTests' otherwise-solid 100,000-point render
// came back empty once when all three collections ran at the same time. The project's own
// precedent (ci.yml sequences EndToEnd and Integration for the identical reason) is to serialize
// rather than fight the contention, so this assembly does the same for its own collections.
[assembly: Parallelization(Mode = ParallelMode.None)]
