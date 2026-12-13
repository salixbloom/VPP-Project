using System.Runtime.CompilerServices;

// Sim.Host reuses the synthetic generator and its input types for seed and adoption settings.
// Keep the executable's types internal to these cooperating assemblies.
[assembly: InternalsVisibleTo("Sim.CityBuilder.Tests")]
[assembly: InternalsVisibleTo("Sim.Host")]
