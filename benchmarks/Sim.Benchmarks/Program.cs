// Sim.Benchmarks: BenchmarkDotNet suites for step kernels, publisher and event queue
// (PLAN.md 0.7, 1.15).
//
//   dotnet run -c Release --project benchmarks/Sim.Benchmarks
//   dotnet run -c Release --project benchmarks/Sim.Benchmarks -- --filter '*UnitStruct*'
using BenchmarkDotNet.Running;
using Sim.Benchmarks;

if (args.Length != 0 && args[0] == "--check-throughput")
{
    return PerformanceGate.Run(args);
}

BenchmarkSwitcher.FromAssembly(typeof(UnitStructBenchmarks).Assembly).Run(args);
return 0;
