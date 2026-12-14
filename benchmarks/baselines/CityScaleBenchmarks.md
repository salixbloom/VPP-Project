# Serial city-scale benchmark baseline

Measured locally on December 13, 2026, using an Intel Core i7-12700K, Windows 11
build 26300.10248, .NET SDK 11.0.100, and BenchmarkDotNet 0.16.0-preview.2.
Each case used one process, two warmup iterations, and five measured iterations.
Each iteration advances a fresh, prewarmed state through 20 simulated seconds.

| Homes | Reference mean | Event-driven mean | Reference / event time | Managed bytes per measured window |
| ---: | ---: | ---: | ---: | ---: |
| 10,000 | 45.88 ms | 25.70 ms | 1.79× | 0 B on both engines |
| 100,000 | 444.64 ms | 249.18 ms | 1.78× | 0 B on both engines |
| 1,000,000 | 4,354.70 ms | 2,446.15 ms | 1.78× | 0 B on both engines |

At one million homes, the means correspond to 4.59 million and 8.18 million
simulated home-seconds per wall second for the reference and event-driven engines,
respectively. BenchmarkDotNet flagged the 10,000-home iterations as shorter than
its 100 ms recommendation. These local values establish an initial comparison
on one worker. The baseline guide records the CI timing thresholds and publisher measurements.

[Full BenchmarkDotNet results](CityScaleBenchmarks.csv) · [Reproduction command](README.md#serial-city-scale)
