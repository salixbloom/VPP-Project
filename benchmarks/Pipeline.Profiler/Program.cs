// Runs the whole system on a city of any size, measures it, and says where the time went
// (decision 0087). Needs Docker, and port 1883 free.
//
//   dotnet run -c Release --project benchmarks/Pipeline.Profiler -- --homes 75000 --seconds 60
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pipeline.Profiler;
using ServiceDefaults;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (ProfilerOptions.Parse(args) is not { } options)
{
    await Console.Error.WriteLineAsync(ProfilerOptions.Usage).ConfigureAwait(false);
    return 1;
}

string[] services = ["sim-host", "vpp-ingest", "market-sim", "dashboard"];
string scenarioPath = Path.GetTempFileName();
try
{
    JsonNode scenario = JsonNode.Parse(await File.ReadAllTextAsync(options.ScenarioPath).ConfigureAwait(false))!;
    JsonNode city = scenario["syntheticCity"] ?? throw new InvalidDataException("The scenario needs a syntheticCity.");
    if (options.Homes is { } homes)
    {
        city["homeCount"] = homes;
        city["circuitCount"] = Math.Max(2, homes / 1500);
        city["substationCount"] = Math.Max(1, homes / 15000);
    }

    scenario["speed"] = options.Speed;
    await File.WriteAllTextAsync(scenarioPath, scenario.ToJsonString()).ConfigureAwait(false);

    Console.WriteLine($"Starting {city["homeCount"]} homes on {city["circuitCount"]} circuits, "
        + (options.Speed == 0 ? "as fast as it will go..." : $"at {options.Speed}x..."));
    IDistributedApplicationTestingBuilder builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
        [$"--SIM_SCENARIO_PATH={scenarioPath}", "--RULES_PROFILE=RtoBaaja2108", "--LIVE_CAPACITY_SETTLEMENT=true",
            $"--TELEMETRY_STORAGE={options.Storage}"]).ConfigureAwait(false);
    builder.Services.AddLogging(logging => logging.ClearProviders());
    DistributedApplication app = await builder.BuildAsync().ConfigureAwait(false);
    await using (app.ConfigureAwait(false))
    {
        await app.StartAsync().ConfigureAwait(false);
        using CancellationTokenSource startup = new(TimeSpan.FromMinutes(5));
        foreach (string service in services)
        {
            await app.ResourceNotifications.WaitForResourceHealthyAsync(service, startup.Token).ConfigureAwait(false);
        }

        Dictionary<string, HttpClient> clients = services.ToDictionary(name => name, name => app.CreateHttpClient(name));
        await WaitForFirstStepsAsync(clients["sim-host"], startup.Token).ConfigureAwait(false);
        Console.WriteLine($"Warming up for {options.WarmupSeconds} s, then measuring for {options.Seconds} s.");
        await Task.Delay(TimeSpan.FromSeconds(options.WarmupSeconds)).ConfigureAwait(false);

        Dictionary<string, ProfileSnapshot> before = await ReadAsync(clients).ConfigureAwait(false);
        Task<IReadOnlyDictionary<string, string>> containers = ContainerCpuAsync(TimeSpan.FromSeconds(options.Seconds / 2.0));
        int calls = await CallCircuitsAsync(clients["vpp-ingest"], city["circuitCount"]!.GetValue<int>(),
            TimeSpan.FromSeconds(options.Seconds)).ConfigureAwait(false);
        Dictionary<string, ProfileSnapshot> after = await ReadAsync(clients).ConfigureAwait(false);

        Dictionary<string, ProfileSnapshot> measured = services.ToDictionary(name => name, name => after[name].Since(before[name]));
        Console.WriteLine(ProfileReport.Write(measured, await containers.ConfigureAwait(false), calls));
        if (options.OutputPath is { } output)
        {
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(measured)).ConfigureAwait(false);
        }

        foreach (HttpClient client in clients.Values)
        {
            client.Dispose();
        }
    }
}
finally
{
    File.Delete(scenarioPath);
}

return 0;

static async Task<Dictionary<string, ProfileSnapshot>> ReadAsync(Dictionary<string, HttpClient> clients)
{
    Dictionary<string, ProfileSnapshot> snapshots = [];
    foreach ((string name, HttpClient client) in clients)
    {
        snapshots[name] = (await client.GetFromJsonAsync<ProfileSnapshot>("/profile").ConfigureAwait(false))!;
    }

    return snapshots;
}

static async Task WaitForFirstStepsAsync(HttpClient simulator, CancellationToken ct)
{
    while (true)
    {
        ProfileSnapshot snapshot = (await simulator.GetFromJsonAsync<ProfileSnapshot>("/profile", ct).ConfigureAwait(false))!;
        if (snapshot.Stages.TryGetValue(ProfileReport.EngineStage, out StageReading? steps) && steps.Count >= 3)
        {
            return;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
    }
}

// The VPP calls one circuit every five seconds, so dispatch is part of what gets measured.
static async Task<int> CallCircuitsAsync(HttpClient ingest, int circuits, TimeSpan duration)
{
    long started = Stopwatch.GetTimestamp();
    int calls = 0;
    while (Stopwatch.GetElapsedTime(started) is var elapsed && elapsed < duration)
    {
        JsonNode stats = (await ingest.GetFromJsonAsync<JsonNode>("/stats").ConfigureAwait(false))!;
        long now = stats["circuits"]!.AsArray().Max(circuit => circuit!["lastSimTimeSeconds"]!.GetValue<long>());
        using HttpResponseMessage response = await ingest.PostAsJsonAsync($"/dispatch/pool/{(calls % circuits) + 1}",
            new { TargetKw = 300f, StartTimeSeconds = now + 60, DurationSeconds = 300 }).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        calls++;
        TimeSpan rest = duration - Stopwatch.GetElapsedTime(started);
        await Task.Delay(rest < TimeSpan.Zero ? TimeSpan.Zero : rest < TimeSpan.FromSeconds(5) ? rest : TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    return calls;
}

// Mosquitto and TimescaleDB have no /profile, so Docker says how busy they are.
static async Task<IReadOnlyDictionary<string, string>> ContainerCpuAsync(TimeSpan delay)
{
    await Task.Delay(delay).ConfigureAwait(false);
    try
    {
        using Process docker = Process.Start(new ProcessStartInfo("docker",
            ["stats", "--no-stream", "--format", "{{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}"])
        { RedirectStandardOutput = true })!;
        string output = await docker.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        return output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t')).Where(parts => parts.Length == 3
                && (parts[0].StartsWith("mosquitto-", StringComparison.Ordinal) || parts[0].StartsWith("timescale-", StringComparison.Ordinal)))
            .ToDictionary(parts => parts[0].Split('-')[0], parts => $"{parts[1]} of one core, {parts[2].Split('/')[0].Trim()}");
    }
    catch (System.ComponentModel.Win32Exception)
    {
        return new Dictionary<string, string>();
    }
}
