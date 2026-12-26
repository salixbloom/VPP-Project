using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using ServiceDefaults;

namespace Dashboard.Services;

/// <summary>
/// PLAN-phase2.md 4's server-side downsampling: polls the backend on its own, potentially faster,
/// cadence (<see cref="PollInterval"/>), but broadcasts to every connected client on a separate,
/// fixed cadence (<see cref="BroadcastInterval"/>) regardless of how often the poll actually ran
/// or how many clients are listening. The two loops run concurrently and never block each other -
/// a slow poll (backend briefly unreachable) still lets the broadcast loop push whatever the last
/// good snapshot was, rather than falling silent.
/// </summary>
internal sealed class MapBroadcastService(
    BackendClient backend, SyntheticLayout layout, IHubContext<DashboardHub> hub) : BackgroundService
{
    /// <summary>How often the backend is actually polled.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>How often clients receive an update, regardless of the poll rate above.</summary>
    public static readonly TimeSpan BroadcastInterval = TimeSpan.FromSeconds(1);

    private volatile MapSnapshot _latest = new(0, []);

    private static readonly Stage FetchStage = StageTimings.Stage("map/1 fetch homes");
    private static readonly Stage BuildStage = StageTimings.Stage("map/2 place homes");
    private static readonly Stage SendStage = StageTimings.Stage("map/3 send to browsers");

    /// <summary>The most recently computed snapshot, for a client that connects between broadcasts.</summary>
    public MapSnapshot Latest => _latest;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(PollLoopAsync(stoppingToken), BroadcastLoopAsync(stoppingToken));

    private async Task PollLoopAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(PollInterval);
        do
        {
            HomeMapResponseDto? data;
            using (FetchStage.Measure())
            {
                data = await backend.GetHomeMapAsync(stoppingToken).ConfigureAwait(false);
            }

            if (data is not null)
            {
                using (BuildStage.Measure())
                {
                    _latest = BuildSnapshot(data, layout);
                }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task BroadcastLoopAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(BroadcastInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            using StageScope sending = SendStage.Measure();
            await hub.Clients.All.SendAsync(DashboardHub.MapUpdateMethod, _latest, stoppingToken)
                .ConfigureAwait(false);
        }
    }

    internal static MapSnapshot BuildSnapshot(HomeMapResponseDto data, SyntheticLayout layout)
    {
        var circuits = data.Homes.GroupBy(home => home.CircuitId).OrderBy(group => group.Key).ToArray();
        List<HomePoint> points = new(data.Homes.Count);
        for (int circuitRank = 0; circuitRank < circuits.Length; circuitRank++)
        {
            HomeMapRowDto[] homes = circuits[circuitRank].OrderBy(home => home.HomeId).ToArray();
            for (int rank = 0; rank < homes.Length; rank++)
            {
                HomeMapRowDto home = homes[rank];
                (float x, float y) = home is { MapX: { } mapX, MapY: { } mapY } ? (mapX, mapY) : layout.PositionOf(home.CircuitId, circuitRank, circuits.Length, rank, homes.Length);
                points.Add(new HomePoint(home.HomeId, home.CircuitId, x, y, home.NetLoadKw,
                    home.CircuitConstrained, home.Eligible, home.UnderDispatch, home.Measured, home.LiveKw));
            }
        }

        return new MapSnapshot(data.SimTimeSeconds, points,
            RealGround: data.Homes.Count > 0 && data.Homes.All(home => home is { MapX: not null, MapY: not null }));
    }
}
