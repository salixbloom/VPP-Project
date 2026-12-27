using System.Runtime.CompilerServices;

// The engine's state arrays are exposed publicly as ReadOnlySpan and written through internal
// members, so that a caller holding a SimState cannot corrupt it by accident (PLAN.md 1.2).
//
// Tests write device power and state directly to set up conservation and edge-case scenarios.
[assembly: InternalsVisibleTo("Sim.Core.Tests")]

// The benchmarks need the same write access to set up their scenarios.
[assembly: InternalsVisibleTo("Sim.Benchmarks")]

// Seed storage states in the full-city equivalence scenario.
[assembly: InternalsVisibleTo("Sim.Validation.Tests")]
