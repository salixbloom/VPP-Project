using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Xunit;

namespace Vpp.Fleet.Tests;

/// <summary>
/// PLAN-phase2.md 2.2: "availability estimates never exceed device ratings, whatever readings
/// arrive." A deterministic sweep rather than a randomized generator - this repo has no
/// property-testing library, and `System.Random` is CA5394 even for a fixed seed, so a
/// combinatorial sweep over kinds, ratings, readings and query times is the equivalent check with
/// no new dependency.
/// </summary>
[Trait("Category", "Property")]
public sealed class FleetStatePropertyTests
{
    private static readonly DeviceKind[] AllKinds =
    [
        DeviceKind.Unspecified, DeviceKind.Battery, DeviceKind.EvCharger,
        DeviceKind.SolarPv, DeviceKind.HeatPump, DeviceKind.WaterHeater, DeviceKind.BaseLoad,
    ];

    // Includes an intentionally absurd reading (1000x a realistic rating) - the property must
    // hold even when the telemetry itself is garbage, since availability is never derived from
    // the reading's own power value (decision 0054).
    private static readonly float[] ReadingPowers = [-50f, 0f, 3.5f, 5000f];

    private static readonly long[] QueryOffsets = [0, 1, 60, 150, 300, 301, 100_000];

    [Fact]
    public void Availability_never_exceeds_the_registered_nameplate_across_every_combination()
    {
        uint nextDeviceId = 1;
        foreach (DeviceKind kind in AllKinds)
        {
            foreach (float reportedPowerKw in ReadingPowers)
            {
                uint deviceId = nextDeviceId++;
                const float MaxCharge = 5f;
                const float MaxDischarge = 7f;

                DeviceRegistry registry = new();
                registry.Load(new Registry
                {
                    Devices =
                    {
                        new DeviceInfo
                        {
                            DeviceId = deviceId,
                            Kind = kind,
                            MaxChargeKw = MaxCharge,
                            MaxDischargeKw = MaxDischarge,
                        },
                    },
                });

                FleetState state = new(registry);
                state.Record(new DeviceReading
                {
                    DeviceId = deviceId,
                    SimTimeSeconds = 0,
                    PowerKw = reportedPowerKw,
                });

                foreach (long queryTime in QueryOffsets)
                {
                    DeviceSnapshot snapshot = state.Snapshot(deviceId, queryTime)!;

                    snapshot.AvailableChargeKw.ShouldBeLessThanOrEqualTo(MaxCharge,
                        $"kind={kind} power={reportedPowerKw} t={queryTime}");
                    snapshot.AvailableDischargeKw.ShouldBeLessThanOrEqualTo(MaxDischarge,
                        $"kind={kind} power={reportedPowerKw} t={queryTime}");
                    snapshot.AvailableChargeKw.ShouldBeGreaterThanOrEqualTo(0f);
                    snapshot.AvailableDischargeKw.ShouldBeGreaterThanOrEqualTo(0f);
                }
            }
        }
    }

    [Fact]
    public void Availability_for_a_device_absent_from_the_registry_is_always_zero()
    {
        DeviceRegistry registry = new(); // nothing loaded
        FleetState state = new(registry);

        foreach (float reportedPowerKw in ReadingPowers)
        {
            state.Record(new DeviceReading { DeviceId = 1, SimTimeSeconds = 0, PowerKw = reportedPowerKw });

            foreach (long queryTime in QueryOffsets)
            {
                DeviceSnapshot snapshot = state.Snapshot(1, queryTime)!;
                snapshot.AvailableChargeKw.ShouldBe(0f);
                snapshot.AvailableDischargeKw.ShouldBe(0f);
            }
        }
    }
}
