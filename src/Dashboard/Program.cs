// Dashboard: operator dashboard (PLAN.md 0.6, PLAN-phase2.md 4).
// A Blazor Server app: SignalR hub with server-side downsampling feeding a WebGL point-cloud
// view (decision 0069 - MapLibre/deck.gl need real geographic coordinates this solution has
// never had, so the map renders a synthetic circuit/device layout, not fake Spokane geography),
// plus Fleet/Events/Forecast/Money/System-health views, replay and sim controls.
using Dashboard.Components;
using Dashboard.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ServiceDefaults;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("dashboard");

builder.Services.AddRazorComponents().AddInteractiveServerComponents(options => options.DetailedErrors = builder.Environment.IsDevelopment());

// Aspire's WithReference injects services__<name>__http__0 for each referenced project -
// resolved here directly rather than through Microsoft.Extensions.ServiceDiscovery, since there
// are exactly three fixed, known names to reach and nothing resolves a logical name dynamically.
foreach (string serviceName in (string[])["sim-host", "vpp-ingest", "market-sim"])
{
    string baseAddress = builder.Configuration[$"services:{serviceName}:http:0"]
        ?? throw new InvalidOperationException(
            $"Missing services:{serviceName}:http:0 - the AppHost must reference '{serviceName}'.");
    builder.Services.AddHttpClient(serviceName, client =>
    {
        client.BaseAddress = new Uri(baseAddress);

        // Aspire's proxy keeps accepting connections for a process that has exited, so a request
        // to a dead Sim.Host hangs instead of failing, and the default 100 s timeout left the
        // operator's click unanswered (decision 0078). Its endpoints only read or set in-memory
        // state. The other two run queries that can legitimately take longer.
        if (serviceName == "sim-host")
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        }
    });
}

builder.Services.AddSingleton<BackendClient>(
    services => new BackendClient(services.GetRequiredService<IHttpClientFactory>()));
builder.Services.AddSingleton<CityMonitor>();
builder.Services.AddHostedService(services => services.GetRequiredService<CityMonitor>());
builder.Services.AddSingleton<SyntheticLayout>();
builder.Services.AddSingleton<MapBroadcastService>(
    services => new MapBroadcastService(
        services.GetRequiredService<BackendClient>(),
        services.GetRequiredService<SyntheticLayout>(),
        services.GetRequiredService<IHubContext<DashboardHub>>()));
builder.Services.AddHostedService(services => services.GetRequiredService<MapBroadcastService>());
if (builder.Configuration.GetConnectionString("telemetry") is { } archiveConnection)
{
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(archiveConnection));
    builder.Services.AddSingleton<ReplayFrameStore>();
    builder.Services.AddHostedService<ReplayRecorder>();
}

WebApplication app = builder.Build();
app.MapDefaultEndpoints();
if (app.Services.GetService<ReplayFrameStore>() is { } archive)
{
    await archive.EnsureCreatedAsync(CancellationToken.None).ConfigureAwait(false);
    app.MapGet("/replay/frames", async (CancellationToken ct) =>
        Results.Json(await archive.TimesAsync(ct).ConfigureAwait(false)));
    app.MapGet("/replay/frames/{time:long}", async (long time, CancellationToken ct) =>
        await archive.ReadAsync(time, ct).ConfigureAwait(false) is { } frame ? Results.Json(frame) : Results.NotFound());
    app.MapGet("/replay/frames/{time:long}/map", async (long time, CancellationToken ct) =>
        await archive.ReadAsync(time, ct).ConfigureAwait(false) is { } frame ? Results.Json(frame.Map) : Results.NotFound());
}

app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapHub<DashboardHub>(DashboardHub.Path);

await app.RunAsync().ConfigureAwait(false);
