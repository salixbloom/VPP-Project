using Contracts.V1;

namespace Vpp.Fleet;

/// <summary>
/// Device metadata looked up by ID, built from the <c>Registry</c> message published once per run
/// on <c>sim/registry</c>. Decision 0054: 2.2 needs only the lookup, to clamp availability to
/// nameplate ratings; 2.3 ("device registry and enrollment") adds enforcing enrollment terms on
/// top of this, not a second copy of it.
/// </summary>
public sealed class DeviceRegistry
{
    private volatile RegistrySnapshot _snapshot = new(null,
        new Dictionary<uint, DeviceInfo>(), new Dictionary<uint, HomeInfo>());

    /// <summary>Highest <c>run_id</c> applied so far, or null before the first registry arrives.</summary>
    public uint? RunId => _snapshot.RunId;

    /// <summary>The homes and devices from the same registry publication.</summary>
    public RegistrySnapshot Snapshot() => _snapshot;

    /// <summary>
    /// Replaces the registry wholesale. The registry is published once per run (not
    /// incrementally), so loading one fully replaces whatever came before rather than merging.
    /// </summary>
    public void Load(Registry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        _snapshot = new RegistrySnapshot(registry.RunId,
            registry.Devices.ToDictionary(d => d.DeviceId),
            registry.Homes.ToDictionary(h => h.HomeId));
    }

    /// <summary>Looks up a device's static metadata, or null if it is not (yet) known.</summary>
    public DeviceInfo? Find(uint deviceId) =>
        _snapshot.Devices.TryGetValue(deviceId, out DeviceInfo? info) ? info : null;

    /// <summary>
    /// The circuit a device's home belongs to (decision 0006's hierarchy), or null if the device
    /// or its home is not known - needed to address <c>vpp/dispatch/{circuit}</c> (decision 0055).
    /// </summary>
    public uint? CircuitFor(uint deviceId)
    {
        RegistrySnapshot snapshot = _snapshot;
        if (!snapshot.Devices.TryGetValue(deviceId, out DeviceInfo? device))
        {
            return null;
        }

        return snapshot.Homes.TryGetValue(device.HomeId, out HomeInfo? home) ? home.CircuitId : null;
    }
}

/// <summary>A consistent view of a registry for a single run.</summary>
public sealed record RegistrySnapshot(uint? RunId, IReadOnlyDictionary<uint, DeviceInfo> Devices,
    IReadOnlyDictionary<uint, HomeInfo> Homes)
{
    public ILookup<uint, DeviceInfo> DevicesByHome { get; } = Devices.Values.ToLookup(device => device.HomeId);

    public ILookup<uint, HomeInfo> HomesByCircuit { get; } = Homes.Values.ToLookup(home => home.CircuitId);
}
