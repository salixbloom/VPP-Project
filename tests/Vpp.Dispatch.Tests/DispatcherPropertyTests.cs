using Contracts.V1;
using Shouldly;
using Vpp.Dispatch;
using Vpp.Fleet;
using Xunit;

namespace Vpp.Dispatch.Tests;

/// <summary>
/// PLAN-phase2.md 2.3/2.6: "no dispatch command ever violates an owner's enrollment terms,"
/// checked independently of <see cref="EnrollmentValidator"/>'s own logic - re-deriving each
/// bound from the device's raw fields rather than re-running the validator's code path, so a bug
/// shared between the check and the checked code cannot hide. A deterministic sweep, not a
/// randomized generator: no property-testing library here, and <c>System.Random</c> is CA5394
/// even seeded (same reasoning as <c>FleetStatePropertyTests</c>).
/// </summary>
[Trait("Category", "Property")]
public sealed class DispatcherPropertyTests
{
    private static readonly float[] Socs = [0f, 0.1f, 0.3f, 0.5f, 0.8f, 1f];
    private static readonly float[] Setpoints = [-10f, -5f, -4.9f, -1f, 0f, 1f, 4.9f, 5f, 10f];
    private static readonly uint[] Durations = [0, 60, 900, 901, 86_400];
    private static readonly bool[] EnrolledStates = [true, false];

    [Fact]
    public void Every_issued_command_satisfies_every_enrollment_term_independently_checked()
    {
        const float MaxCharge = 5f;
        const float MaxDischarge = 5f;
        const double CapacityKwh = 10;
        const float ReserveFloor = 0.3f;
        const uint MaxEventDuration = 900;

        uint nextDeviceId = 1;
        foreach (bool enrolled in EnrolledStates)
        {
            foreach (float soc in Socs)
            {
                foreach (float setpointKw in Setpoints)
                {
                    foreach (uint durationSeconds in Durations)
                    {
                        uint deviceId = nextDeviceId++;
                        DeviceInfo device = new()
                        {
                            DeviceId = deviceId,
                            Enrolled = enrolled,
                            MaxChargeKw = MaxCharge,
                            MaxDischargeKw = MaxDischarge,
                            CapacityKwh = CapacityKwh,
                            ReserveFloorFraction = ReserveFloor,
                            MaxEventDurationSeconds = MaxEventDuration,
                        };

                        DeviceRegistry registry = new();
                        registry.Load(new Registry { Devices = { device } });
                        FleetState fleet = new(registry);
                        fleet.Record(new DeviceReading
                        {
                            DeviceId = deviceId,
                            SimTimeSeconds = 0,
                            StateOfChargeFraction = soc,
                        });

                        Dispatcher dispatcher = new(registry, fleet, new EventHistory());
                        DispatchOutcome outcome = dispatcher.Dispatch(
                            [deviceId], setpointKw, startTimeSeconds: 0, durationSeconds)[0];

                        if (outcome.Command is null)
                        {
                            continue; // denied - nothing to check a bound against.
                        }

                        string ctx = $"enrolled={enrolled} soc={soc} setpoint={setpointKw} duration={durationSeconds}";

                        enrolled.ShouldBeTrue(ctx);
                        setpointKw.ShouldBeLessThanOrEqualTo(MaxCharge, ctx);
                        (-setpointKw).ShouldBeLessThanOrEqualTo(MaxDischarge, ctx);
                        durationSeconds.ShouldBeLessThanOrEqualTo(MaxEventDuration, ctx);

                        if (setpointKw < 0)
                        {
                            double drawnKwh = Math.Abs(setpointKw) * (durationSeconds / 3600.0);
                            double projectedSoc = soc - (drawnKwh / CapacityKwh);
                            // Same float-precision tolerance as EnrollmentValidator itself: a
                            // request landing exactly on the floor must not fail this independent
                            // check just because float/double arithmetic put it a few ULPs under.
                            projectedSoc.ShouldBeGreaterThanOrEqualTo(ReserveFloor - 1e-6, ctx);
                        }
                    }
                }
            }
        }
    }
}
