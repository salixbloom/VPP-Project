using EndToEnd.Tests;
using Xunit.Sdk;
using Xunit.v3;

// Every collection here is heavy: a full Aspire stack, a real browser, or both. Side by side they
// starve each other of CPU and the browser misses its limits, so they take turns.
[assembly: Parallelization(Mode = ParallelMode.None)]
[assembly: ShowHostLogOnFailure]
