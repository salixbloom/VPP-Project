using System.Text.Json;
using Xunit;

namespace Sim.Validation.Tests;

public sealed class SpokaneDemandAcceptanceTests
{
    [Theory]
    [InlineData("2021-06", "shape_passed", "pearson_r", "minimum Pearson correlation")]
    [InlineData("2024-01", "shape_passed", "pearson_r", "minimum Pearson correlation")]
    [InlineData("2021-06", "peak_timing_passed", "median_daily_peak_error_hours", "maximum median daily peak error")]
    [InlineData("2024-01", "peak_timing_passed", "median_daily_peak_error_hours", "maximum median daily peak error")]
    [InlineData("annual", "passed", "kwh_per_home", "annual electricity import range")]
    [InlineData("seasonal", "passed", "simulation_ratio", "winter-to-summer peak ratio range")]
    [Trait("Category", "Validation")]
    public void Historical_demand_meets_screening_range(string section, string passed, string metric, string criterion)
    {
        string path = Environment.GetEnvironmentVariable("VPP_VALIDATION_METRICS")
            ?? throw new InvalidOperationException("VPP_VALIDATION_METRICS is required. Run scripts/validate-demand.sh.");
        using FileStream stream = File.OpenRead(path);
        using JsonDocument report = JsonDocument.Parse(stream);
        JsonElement root = report.RootElement;
        JsonElement result = section is "annual" or "seasonal"
            ? root.GetProperty(section)
            : root.GetProperty("periods").GetProperty(section);

        Assert.True(result.GetProperty(passed).GetBoolean(),
            $"{section} missed the {criterion}. Observed {result.GetProperty(metric).GetRawText()}. See {path}.");
    }
}
