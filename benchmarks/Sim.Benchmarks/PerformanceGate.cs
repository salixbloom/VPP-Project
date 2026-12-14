using System.Globalization;
using Microsoft.VisualBasic.FileIO;

namespace Sim.Benchmarks;

/// <summary>Checks completed BenchmarkDotNet reports against stored workloads and throughput floors.</summary>
internal static class PerformanceGate
{
    private const double MaximumBaselineMultiplier = 3.0;
    private const double MaximumEventToReferenceRatio = 0.85;
    private const double ReferenceHomeSecondsPerSecond = 1_200_000;
    private const double EventHomeSecondsPerSecond = 2_100_000;

    internal static int Run(string[] args)
    {
        if (args is not [_, "smoke" or "full", string reports, string baselines])
        {
            Console.Error.WriteLine("Usage: --check-throughput <smoke|full> <report directory> <baseline directory>");
            return 2;
        }

        try
        {
            int[] scales = args[1] == "smoke" ? [10_000] : [10_000, 100_000, 1_000_000];
            Dictionary<(string, int), double> city = Compare(reports, baselines, "CityScaleBenchmarks", "Homes",
                ["ReferenceWindow", "EventDrivenWindow"], scales);
            foreach (int homes in scales)
            {
                double reference = city[("ReferenceWindow", homes)];
                double events = city[("EventDrivenWindow", homes)];
                RequireHomeThroughput("ReferenceWindow", homes, reference, ReferenceHomeSecondsPerSecond);
                RequireHomeThroughput("EventDrivenWindow", homes, events, EventHomeSecondsPerSecond);
                if (events / reference > MaximumEventToReferenceRatio)
                {
                    throw new InvalidDataException($"Event engine exceeded {MaximumEventToReferenceRatio:P0} of reference time at {homes} homes.");
                }
            }

            Compare(reports, baselines, "CityPublisherBenchmarks", "Readings", ["PublishCircuitBatch"], [100, 1000]);
            Compare(reports, baselines, "EventQueueBenchmarks", "Homes", ["Reschedule256Events"], [500, 5000]);
            Console.WriteLine($"Throughput gate passed for {scales.Length} city scales, publisher and queue.");
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or MalformedLineException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void RequireHomeThroughput(string method, int homes, double seconds, double minimum)
    {
        // Both engine methods advance exactly 20 seconds of the same metered city.
        double throughput = homes * (double)CityScaleBenchmarks.WindowSeconds / seconds;
        if (throughput < minimum)
        {
            throw new InvalidDataException($"{method}/{homes} produced {throughput:F0} home-steps/s, below {minimum:F0}.");
        }
    }

    private static Dictionary<(string, int), double> Compare(string reports, string baselines, string suite,
        string parameter, string[] methods, int[] sizes)
    {
        Dictionary<(string, int), double> actual = Read(Path.Combine(reports, $"Sim.Benchmarks.{suite}-report.csv"), parameter);
        Dictionary<(string, int), double> baseline = Read(Path.Combine(baselines, $"{suite}.csv"), parameter);
        foreach (string method in methods)
        {
            foreach (int size in sizes)
            {
                if (!actual.TryGetValue((method, size), out double observed)
                    || !baseline.TryGetValue((method, size), out double expected))
                {
                    throw new InvalidDataException($"Missing benchmark or baseline: {suite}/{method}/{size}.");
                }

                if (observed > expected * MaximumBaselineMultiplier)
                {
                    throw new InvalidDataException($"{suite}/{method}/{size} exceeded {MaximumBaselineMultiplier:F0}x its stored time baseline.");
                }

                Console.WriteLine($"{suite}/{method}/{size}: {observed:G6} s vs. {expected:G6} s stored.");
            }
        }

        return actual;
    }

    private static Dictionary<(string, int), double> Read(string path, string parameter)
    {
        using TextFieldParser csv = new(path);
        csv.SetDelimiters(",");
        string[] header = csv.ReadFields() ?? [];
        int method = Array.IndexOf(header, "Method");
        int size = Array.IndexOf(header, parameter);
        int mean = Array.IndexOf(header, "Mean");
        if (method < 0 || size < 0 || mean < 0)
        {
            throw new InvalidDataException($"Missing Method, {parameter} or Mean in {path}.");
        }

        Dictionary<(string, int), double> values = [];
        while (csv.ReadFields() is { } row)
        {
            if (row.Length != header.Length
                || !int.TryParse(row[size], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)
                || !TrySeconds(row[mean], out double seconds)
                || !values.TryAdd((row[method], count), seconds))
            {
                throw new InvalidDataException($"Invalid, unmeasured or duplicate benchmark in {path}.");
            }
        }

        return values;
    }

    private static bool TrySeconds(string mean, out double seconds)
    {
        seconds = 0;
        int unit = mean.LastIndexOf(' ');
        if (unit < 0 || !double.TryParse(mean.AsSpan(0, unit), NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out double value))
        {
            return false;
        }

        seconds = value * (mean[(unit + 1)..] switch
        {
            "ns" => 1e-9,
            "us" or "μs" or "µs" => 1e-6,
            "ms" => 1e-3,
            "s" => 1,
            _ => 0,
        });
        return double.IsFinite(seconds) && seconds > 0;
    }
}
