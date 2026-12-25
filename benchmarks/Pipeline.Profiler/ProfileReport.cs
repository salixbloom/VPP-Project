using System.Globalization;
using System.Text;
using ServiceDefaults;

namespace Pipeline.Profiler;

/// <summary>Turns a measured period into a readable table.</summary>
internal static class ProfileReport
{
    internal const string EngineStage = "step/1 simulate homes";
    private const string StepGroup = "step/";

    internal static string Write(IReadOnlyDictionary<string, ProfileSnapshot> services,
        IReadOnlyDictionary<string, string> containers, int calls)
    {
        StringBuilder text = new();
        ProfileSnapshot simulator = services["sim-host"];
        double steps = simulator.Stages.GetValueOrDefault(EngineStage)?.Count ?? 0;
        text.AppendLine().AppendLine(CultureInfo.InvariantCulture,
            $"{steps:N0} simulated seconds in {simulator.ClockSeconds:F1} s: {steps / simulator.ClockSeconds:F1}x real time, with {calls} VPP calls.");
        if (services.Values.Any(service => service.Build != "Release"))
        {
            text.AppendLine("WARNING: a service is not a Release build, so these timings are too slow.");
        }

        text.AppendLine().AppendLine("Where each simulated second goes").AppendLine(CultureInfo.InvariantCulture, $"  {"",-44}{"ms",9}{"share",8}");
        double other = simulator.ClockSeconds;
        foreach ((string name, StageReading stage) in simulator.Stages.Where(pair => pair.Key.StartsWith(StepGroup, StringComparison.Ordinal))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            other -= stage.TotalSeconds;
            AppendShare(name[(StepGroup.Length + 2)..], stage.TotalSeconds);
        }

        AppendShare("everything else", Math.Max(0, other));

        foreach ((string service, ProfileSnapshot profile) in services)
        {
            text.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"{service}: {profile.CpuSeconds / profile.ClockSeconds:F2} cores busy, "
                + $"{profile.WorkingSetBytes / 1048576.0:N0} MB, {profile.AllocatedBytes / 1048576.0 / profile.ClockSeconds:N0} MB/s allocated, "
                + $"{100 * profile.GcPauseSeconds / profile.ClockSeconds:F1}% paused for memory cleanup");
            text.AppendLine(CultureInfo.InvariantCulture,
                $"  {"",-52}{"runs",9}{"avg ms",10}{"p50",10}{"p95",10}{"p99",10}{"at once",9}");
            foreach ((string name, StageReading stage) in profile.Stages.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"  {name,-52}{stage.Count,9:N0}{stage.MeanMs,10:N2}"
                    + $"{stage.PercentileMs(0.5),10:N2}{stage.PercentileMs(0.95),10:N2}{stage.PercentileMs(0.99),10:N2}"
                    + $"{stage.TotalSeconds / profile.ClockSeconds,9:F2}");
            }
        }

        text.AppendLine().AppendLine("Containers, halfway through");
        foreach ((string name, string use) in containers)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {name,-12}{use}");
        }

        return text.ToString();

        void AppendShare(string name, double seconds) => text.AppendLine(CultureInfo.InvariantCulture,
            $"  {name,-44}{(steps == 0 ? 0 : 1000 * seconds / steps),9:N1}{seconds / simulator.ClockSeconds,8:P0}");
    }
}
