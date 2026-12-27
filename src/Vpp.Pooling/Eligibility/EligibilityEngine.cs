using Vpp.Fleet;
using Vpp.Rules;

namespace Vpp.Eligibility;

/// <summary>
/// Evaluates the fleet against the active <see cref="RulesProfile"/>, continuously -
/// <c>PLAN-phase2.md</c> 2.4. "Continuously" means recomputed whenever asked, the same shape as
/// <see cref="FleetState"/> itself (decision 0054): a pure function of (registry, recorded
/// readings, query time, profile), not a background timer. No answer is cached, so a change in
/// state or in freshness is reflected on the very next call.
/// </summary>
public sealed class EligibilityEngine(DeviceRegistry registry, FleetState fleetState)
{
    /// <summary>
    /// Evaluates one device, or <c>null</c> when it cannot be evaluated at all - see
    /// <see cref="FacilitySnapshotBuilder.Build"/>.
    /// </summary>
    public EligibilityResult? Evaluate(uint deviceId, long nowSimTimeSeconds, RulesProfile profile)
    {
        FacilitySnapshot? snapshot = FacilitySnapshotBuilder.Build(
            registry.Find(deviceId), fleetState.Snapshot(deviceId, nowSimTimeSeconds));

        return snapshot is null ? null : FacilityEligibility.Evaluate(snapshot.Value, profile);
    }

    /// <summary>
    /// Evaluates every device <see cref="FleetState"/> currently has a reading for, ordered by
    /// device ID. A registered device that has never reported is absent from
    /// <see cref="FleetState.AllSnapshots"/> already, so it is absent here too rather than
    /// defaulted to an answer.
    /// </summary>
    public IReadOnlyList<EligibilityResult> EvaluateAll(long nowSimTimeSeconds, RulesProfile profile)
    {
        List<EligibilityResult> results = [];

        foreach (DeviceSnapshot fleetSnapshot in fleetState.AllSnapshots(nowSimTimeSeconds))
        {
            FacilitySnapshot? snapshot = FacilitySnapshotBuilder.Build(
                registry.Find(fleetSnapshot.DeviceId), fleetSnapshot);

            if (snapshot is not null)
            {
                results.Add(FacilityEligibility.Evaluate(snapshot.Value, profile));
            }
        }

        return results;
    }
}
