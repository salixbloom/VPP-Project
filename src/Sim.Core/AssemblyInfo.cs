using System.Runtime.CompilerServices;

// The engine's state arrays are exposed publicly as ReadOnlySpan and written through internal
// members, so that a caller holding a SimState cannot corrupt it by accident (PLAN.md 1.2).
//
// Tests need to WRITE device power: steps 1-5 of the step order are stubs owned by later phases
// (1.3, 1.4, 1.6, 1.8), so nothing yet produces a non-zero power, and the conservation properties
// 1.2 requires would be vacuous over an all-zero state. Supplying the inputs that local control
// will eventually compute is what makes steps 6 and 7 testable now.
[assembly: InternalsVisibleTo("Sim.Core.Tests")]

// The benchmark needs the same write access for the same reason: PLAN.md 1.2 requires a
// MemoryDiagnoser benchmark of the step kernel, and measuring it over an all-zero state would not
// show whether the figure meant anything.
[assembly: InternalsVisibleTo("Sim.Benchmarks")]

// Seed storage states in the full-city equivalence scenario.
[assembly: InternalsVisibleTo("Sim.Validation.Tests")]
