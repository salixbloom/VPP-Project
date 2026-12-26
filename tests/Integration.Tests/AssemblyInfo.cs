using Xunit.Sdk;
using Xunit.v3;

// The collections here each start their own Docker containers. Side by side they compete for the
// machine and the Docker daemon, and tests time out waiting for a container, so they take turns.
[assembly: Parallelization(Mode = ParallelMode.None)]
