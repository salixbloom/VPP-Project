using System.Text.Json.Nodes;
using EndToEnd.Tests;
using Xunit;

namespace Dashboard.E2E.Tests;

/// <summary>Runs the whole stack on a scenario written to a temporary file, deleted afterwards.</summary>
public abstract class ScenarioFixture : IAsyncLifetime
{
    private string? _scenarioPath;
    internal AppHostFixture Host { get; } = new();

    public abstract ValueTask InitializeAsync();

    protected async Task StartAsync(JsonNode scenario, params string[] args)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(args);
        _scenarioPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(_scenarioPath, scenario.ToJsonString(), TestContext.Current.CancellationToken);
        await Host.InitializeAsync([$"--SIM_SCENARIO_PATH={_scenarioPath}", .. args]);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Host.DisposeAsync();
        }
        finally
        {
            if (_scenarioPath is not null)
            {
                File.Delete(_scenarioPath);
            }
        }

        GC.SuppressFinalize(this);
    }
}
