using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;

namespace Sim.Benchmarks;

/// <summary>Measures the event calendar's peek, dequeue and reschedule operations, including tied deadlines.</summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 8)]
public class EventQueueBenchmarks
{
    private PriorityQueue<int, long> _calendar = null!;

    [Params(500, 5000)]
    public int Homes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _calendar = new PriorityQueue<int, long>(Homes);
        for (int home = 0; home < Homes; home++)
        {
            _calendar.Enqueue(home, home / 8);
        }
    }

    [Benchmark]
    public long Reschedule256Events()
    {
        long last = 0;
        for (int item = 0; item < 256 && _calendar.TryPeek(out int home, out long due); item++)
        {
            _calendar.Dequeue();
            _calendar.Enqueue(home, due + 1 + (home % 300));
            last = due;
        }

        return last;
    }
}
