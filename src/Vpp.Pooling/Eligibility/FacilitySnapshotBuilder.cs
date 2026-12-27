using Contracts.V1;
using Vpp.Fleet;
using Vpp.Rules;

namespace Vpp.Eligibility;

/// <summary>
/// Builds a <see cref="FacilitySnapshot"/> from the VPP's current belief about one device -
/// <c>PLAN-phase2.md</c> 2.4. See decision 0056 for why each field is mapped the way it is,
/// including the two (<see cref="FacilitySnapshot.DispatchableOnSignal"/>,
/// <see cref="FacilitySnapshot.SecondsToDeliver"/>) that reflect a modelling gap rather than a
/// rule.
/// </summary>
public static class FacilitySnapshotBuilder
{
    /// <summary>
    /// Builds a snapshot, or <c>null</c> when there is nothing to build one from: no registry
    /// entry, or a device that has never sent a reading. Decision 0056: a device nothing has been
    /// heard from has no eligibility answer, not a false one.
    /// </summary>
    public static FacilitySnapshot? Build(DeviceInfo? device, DeviceSnapshot? fleetSnapshot)
    {
        if (device is null || fleetSnapshot is null)
        {
            return null;
        }

        return new FacilitySnapshot(
            DeviceId: device.DeviceId,
            Kind: device.Kind,
            RatedKw: device.MaxDischargeKw,
            BehindRetailMeter: true,
            DispatchableOnSignal: device.Kind == DeviceKind.Battery,
            HasSettlementGradeMetering: true,
            SecondsToDeliver: 0,
            DeliverableKw: fleetSnapshot.AvailableDischargeKw,
            Enrolled: device.Enrolled,
            ReadingIsFresh: fleetSnapshot.Confidence > 0f);
    }
}
