using System.Runtime.CompilerServices;

// Sim.Host and Sim.Benchmarks reuse the synthetic generator and its seeded inputs.
// Keep the executable's types internal to these cooperating assemblies.
[assembly: InternalsVisibleTo("Sim.CityBuilder.Tests")]
[assembly: InternalsVisibleTo("Sim.Host")]
[assembly: InternalsVisibleTo("Sim.Benchmarks")]
