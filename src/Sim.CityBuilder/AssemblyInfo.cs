using System.Runtime.CompilerServices;

// Sim.CityBuilder's types are internal because CA1515 is correct for an application assembly: this
// is the offline tool PLAN.md's layout describes, not a library. The CITY MODEL it produces is
// public and lives in Sim.Core, where the engine can load it; only generation is private here.
[assembly: InternalsVisibleTo("Sim.CityBuilder.Tests")]
