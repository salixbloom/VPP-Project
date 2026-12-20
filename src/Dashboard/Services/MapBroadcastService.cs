using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;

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

    /// <summary>The most recently computed snapshot, for a client that connects between broadcasts.</summary>
    public MapSnapshot Latest => _latest;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(PollLoopAsync(stoppingToken), BroadcastLoopAsync(stoppingToken));

    private async Task PollLoopAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(PollInterval);
        do
        {
            _latest = await ComputeSnapshotAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task BroadcastLoopAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(BroadcastInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await hub.Clients.All.SendAsync(DashboardHub.MapUpdateMethod, _latest, stoppingToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<MapSnapshot> ComputeSnapshotAsync(CancellationToken ct)
    {
        IReadOnlyList<DeviceSnapshotDto> fleet = await backend.GetFleetAsync(ct).ConfigureAwait(false);
        IReadOnlyList<PoolDto> pools = await backend.GetPoolsAsync(ct).ConfigureAwait(false);
        IReadOnlyList<EligibilityResultDto> eligibility = await backend.GetEligibilityAsync(ct).ConfigureAwait(false);

        if (fleet.Count == 0)
        {
            return new MapSnapshot(0, []);
        }

        Dictionary<uint, bool> constrainedByCircuit = pools.ToDictionary(pool => pool.CircuitId, pool => pool.CircuitConstrained);
        Dictionary<uint, uint> circuitByDevice = [];
        foreach (PoolDto pool in pools)
        {
            foreach (uint deviceId in pool.DeviceIds)
            {
                circuitByDevice[deviceId] = pool.CircuitId;
            }
        }

        HashSet<uint> eligibleDevices = [.. eligibility.Where(result => result.IsEligible).Select(result => result.DeviceId)];

        uint[] circuitIds = [.. constrainedByCircuit.Keys.Order()];
        Dictionary<uint, int> circuitRank = [];
        for (int i = 0; i < circuitIds.Length; i++)
        {
            circuitRank[circuitIds[i]] = i;
        }

        Dictionary<uint, List<uint>> devicesByCircuit = [];
        foreach (DeviceSnapshotDto device in fleet)
        {
            uint circuitId = circuitByDevice.GetValueOrDefault(device.DeviceId, 0u);
            if (!devicesByCircuit.TryGetValue(circuitId, out List<uint>? devices))
            {
                devices = [];
                devicesByCircuit[circuitId] = devices;
            }

            devices.Add(device.DeviceId);
        }

        List<HomePoint> points = [];
        foreach (DeviceSnapshotDto device in fleet)
        {
            uint circuitId = circuitByDevice.GetValueOrDefault(device.DeviceId, 0u);
            List<uint> siblings = devicesByCircuit[circuitId];
            int deviceRank = siblings.IndexOf(device.DeviceId);
            int circuitRankValue = circuitRank.TryGetValue(circuitId, out int rank) ? rank : 0;

            (float x, float y) = layout.PositionOf(
                circuitId, circuitRankValue, Math.Max(1, circuitIds.Length), deviceRank, siblings.Count);

            points.Add(new HomePoint(
                device.DeviceId, circuitId, x, y, device.LastPowerKw,
                constrainedByCircuit.GetValueOrDefault(circuitId), eligibleDevices.Contains(device.DeviceId)));
        }

        long simTimeSeconds = fleet.Max(device => device.LastSimTimeSeconds);
        return new MapSnapshot(simTimeSeconds, points);
    }
}
