using Contracts.V1;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Core.Devices;
using DeviceKind = Contracts.V1.DeviceKind;

namespace Sim.Host;

/// <summary>Static city metadata on the registry contract, before any telemetry.</summary>
internal static class CityRegistry
{
    internal static Registry Build(City city, uint runId, HomePlacement? placement = null)
    {
        Registry registry = new() { RunId = runId };
        for (int home = 0; home < city.HomeCount; home++)
        {
            int circuit = city.HomeCircuitIndex[home];
            HomeInfo info = new()
            {
                HomeId = city.HomeIds[home],
                TransformerId = (uint)city.HomeTransformerIndex[home] + 1,
                CircuitId = (uint)circuit + 1,
                SubstationId = (uint)city.CircuitSubstationIndex[circuit] + 1,
            };
            if (placement is not null)
            {
                info.MapX = placement.X[home];
                info.MapY = placement.Y[home];
            }

            registry.Homes.Add(info);
        }

        foreach (DeviceTable table in city.Devices)
        {
            // The two DeviceKind enums share their wire values (Architecture.Tests).
            DeviceKind kind = (DeviceKind)table.Kind;
            for (int row = 0; row < table.Count; row++)
            {
                registry.Devices.Add(new DeviceInfo
                {
                    DeviceId = table.DeviceIds[row],
                    HomeId = city.HomeIds[table.HomeIndices[row]],
                    Kind = kind,
                    MaxChargeKw = table.MaxChargeKw[row],
                    MaxDischargeKw = table.MaxDischargeKw[row],
                    CapacityKwh = table.CapacityKwh[row],
                    Enrolled = table.Enrolled[row],
                    ReserveFloorFraction = kind == DeviceKind.Battery ? BatterySpec.Typical.ReserveFloorFraction : 0,
                    // The city file has no per-owner event limits. Zero is unlimited in
                    // the VPP's EnrollmentValidator, consistent with the simulator.
                    MaxEventsPerDay = 0,
                    MaxEventDurationSeconds = 0,
                });
            }
        }

        return registry;
    }
}
