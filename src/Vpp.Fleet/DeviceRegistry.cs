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
    private Dictionary<uint, DeviceInfo> _devices = [];
    private Dictionary<uint, HomeInfo> _homes = [];

    /// <summary>Highest <c>run_id</c> applied so far, or null before the first registry arrives.</summary>
    public uint? RunId { get; private set; }

    /// <summary>
    /// Replaces the registry wholesale. The registry is published once per run (not
    /// incrementally), so loading one fully replaces whatever came before rather than merging.
    /// </summary>
    public void Load(Registry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        _devices = registry.Devices.ToDictionary(d => d.DeviceId);
        _homes = registry.Homes.ToDictionary(h => h.HomeId);
        RunId = registry.RunId;
    }

    /// <summary>Looks up a device's static metadata, or null if it is not (yet) known.</summary>
    public DeviceInfo? Find(uint deviceId) =>
        _devices.TryGetValue(deviceId, out DeviceInfo? info) ? info : null;

    /// <summary>
    /// The circuit a device's home belongs to (decision 0006's hierarchy), or null if the device
    /// or its home is not known - needed to address <c>vpp/dispatch/{circuit}</c> (decision 0055).
    /// </summary>
    public uint? CircuitFor(uint deviceId)
    {
        if (!_devices.TryGetValue(deviceId, out DeviceInfo? device))
        {
            return null;
        }

        return _homes.TryGetValue(device.HomeId, out HomeInfo? home) ? home.CircuitId : null;
    }
}
