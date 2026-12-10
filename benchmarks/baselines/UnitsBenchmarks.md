```

BenchmarkDotNet v0.16.0-preview.2, Windows 11 (10.0.26300.9974)
12th Gen Intel Core i7-12700K 3.61GHz, 1 CPU, 20 logical and 12 physical cores
Memory: 31.73 GB Total, 2.36 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v3
  Job-SNYTAA : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v3

IterationCount=10  LaunchCount=1  RunStrategy=Throughput  
WarmupCount=3  

```
| Method               | Mean     | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|--------------------- |---------:|----------:|----------:|------:|--------:|----------:|------------:|
| EnergyFromPower      | 9.307 μs | 0.0588 μs | 0.0389 μs |  1.00 |    0.00 |         - |          NA |
| SplitImportExport    | 7.526 μs | 0.3675 μs | 0.2431 μs |  0.81 |    0.03 |         - |          NA |
| PowerEnergyRoundTrip | 9.599 μs | 0.0644 μs | 0.0426 μs |  1.03 |    0.01 |         - |          NA |
