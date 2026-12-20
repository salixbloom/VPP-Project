using Microsoft.AspNetCore.SignalR;

namespace Dashboard.Services;

/// <summary>
/// PLAN-phase2.md 4: "SignalR hub with server-side downsampling so clients get updates at a
/// fixed rate." Carries no behaviour of its own - <see cref="MapBroadcastService"/> pushes to
/// every connected client at one fixed rate regardless of how many are connected or how often
/// the backend itself was polled, which is the downsampling itself and also what keeps "several
/// open dashboards" (the Load test) from costing more backend polling: one poller, broadcast to
/// everyone, not one poller per client.
/// </summary>
public sealed class DashboardHub : Hub
{
    /// <summary>The route <see cref="Program"/> maps this hub at, and the one map.js connects to.</summary>
    public const string Path = "/hubs/dashboard";

    /// <summary>The client method name <see cref="MapBroadcastService"/> invokes with each tick's <see cref="MapSnapshot"/>.</summary>
    public const string MapUpdateMethod = "mapUpdate";
}
