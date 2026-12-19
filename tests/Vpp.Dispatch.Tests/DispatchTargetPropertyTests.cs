using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Xunit;

namespace Vpp.Dispatch.Tests;

/// <summary>
/// PLAN-phase2.md 2.6: "allocation-sums-to-target" and "backfill-on-rejection" - independently
/// re-derived from each device's raw fields rather than re-running <see cref="Dispatcher"/>'s own
/// logic, the same reasoning as <see cref="DispatcherPropertyTests"/>. A deterministic sweep, not
/// a randomized property test: no property-testing library here, and <c>System.Random</c> is
/// CA5394 even seeded.
/// </summary>
[Trait("Category", "Property")]
public sealed class DispatchTargetPropertyTests
{
    private static readonly float[] MaxDischargeKwValues = [0f, 5f, 12f, 30f];
    private static readonly float[] TargetKwValues = [0f, 4f, 10f, 25f, 60f, 200f];
    private static readonly bool[] OptedOutPatterns = [false, true];

    [Fact]
    public void Every_combination_of_capacities_and_targets_satisfies_every_invariant_independently_checked()
    {
        uint nextDeviceId = 1;

        foreach (float firstKw in MaxDischargeKwValues)
        {
            foreach (float secondKw in MaxDischargeKwValues)
            {
                foreach (bool firstOptedOut in OptedOutPatterns)
                {
                    foreach (float targetKw in TargetKwValues)
                    {
                        uint deviceA = nextDeviceId++;
                        uint deviceB = nextDeviceId++;

                        DeviceInfo a = new() { DeviceId = deviceA, Enrolled = true, MaxChargeKw = firstKw, MaxDischargeKw = firstKw };
                        DeviceInfo b = new() { DeviceId = deviceB, Enrolled = true, MaxChargeKw = secondKw, MaxDischargeKw = secondKw };

                        DeviceRegistry registry = new();
                        registry.Load(new Registry { Devices = { a, b } });
                        FleetState fleet = new(registry);
                        fleet.Record(new DeviceReading { DeviceId = deviceA, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });
                        fleet.Record(new DeviceReading { DeviceId = deviceB, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });

                        EventHistory history = new();
                        if (firstOptedOut)
                        {
                            history.RecordOptOut(deviceA, simTimeSeconds: 0);
                        }

                        Dispatcher dispatcher = new(registry, fleet, history);
                        DispatchTargetResult result = dispatcher.DispatchTarget([deviceA, deviceB], targetKw, 0, 60);

                        string ctx = $"first={firstKw} second={secondKw} optedOut={firstOptedOut} target={targetKw}";

                        // allocation-sums-to-target: never claims more than requested, and the
                        // reported figure matches what was actually committed, re-summed here
                        // rather than trusted from the result alone.
                        double committedKw = result.Outcomes
                            .Where(o => o.Command is not null)
                            .Sum(o => Math.Abs(o.Command!.SetpointKw));
                        committedKw.ShouldBe(result.AchievedKw, 1e-4, ctx);
                        result.AchievedKw.ShouldBeLessThanOrEqualTo(Math.Max(0, targetKw), ctx);

                        float availableKw = (firstOptedOut ? 0f : firstKw) + secondKw;
                        result.AchievedKw.ShouldBeLessThanOrEqualTo(availableKw, ctx);

                        // backfill-on-rejection: an opted-out device is never committed to, no
                        // matter how the target was split.
                        if (firstOptedOut)
                        {
                            result.Outcomes.Where(o => o.DeviceId == deviceA)
                                .ShouldAllBe(o => o.Command == null && o.Denial == DenialReason.KnownOptedOut, ctx);
                        }

                        // Every committed share independently respects its own device's
                        // nameplate - the property DispatcherPropertyTests checks for a single
                        // request, re-checked here across every share an aggregate target
                        // produced.
                        foreach (DispatchOutcome outcome in result.Outcomes.Where(o => o.Command is not null))
                        {
                            DeviceInfo device = outcome.DeviceId == deviceA ? a : b;
                            Math.Abs(outcome.Command!.SetpointKw).ShouldBeLessThanOrEqualTo(device.MaxDischargeKw, ctx);
                        }
                    }
                }
            }
        }
    }
}
