using System.Runtime.CompilerServices;

// Sim.Host's types are internal because CA1515 is correct for an application assembly. The test
// project needs to exercise ClockStateAdapter, so it is granted access rather than the types
// being made public purely for testing.
[assembly: InternalsVisibleTo("Sim.Host.Tests")]
[assembly: InternalsVisibleTo("Integration.Tests")]
[assembly: InternalsVisibleTo("Sim.Benchmarks")]
[assembly: InternalsVisibleTo("Sim.Validation.Tests")]
