using Contracts.V1;
using Shouldly;
using Xunit;

namespace Vpp.Ingest.Tests;

[Trait("Category", "Analytical")]
public sealed class EventDeliveryTests
{
    [Fact]
    public void Measures_each_home_once_and_allocates_its_energy_to_committed_devices()
    {
        DispatchScheduleEntry entry = new(1, 600, 4, 600);
        EventCommitment[] commitments = [new(1, 10, 1), new(2, 10, 3)];
        MeterInterval[] readings = [Meter(0, 1), Meter(300, 1), Meter(600, 0.5), Meter(900, 0.5)];
        EventDeliveryResult result = EventDelivery.Measure(entry, commitments, readings, []);
        result.ExpectedHomes.ShouldBe(1);
        result.MeteredHomes.ShouldBe(1);
        result.MeasuredKwh.ShouldBe(1m);
        result.Devices.Select(device => device.MeasuredKwh).ShouldBe([0.25m, 0.75m]);

        EventDeliveryResult incomplete = EventDelivery.Measure(entry, commitments, readings[..^1], []);
        incomplete.MeasuredKwh.ShouldBeNull();
        incomplete.Devices.ShouldBeEmpty();
        EventDeliveryResult overlappingBaseline = EventDelivery.Measure(entry, commitments, readings, [new(1, 300, 1, 300)]);
        overlappingBaseline.MeasuredKwh.ShouldBeNull();
    }

    [Fact]
    public void Simultaneous_calls_on_the_same_circuit_are_excluded_from_settlement()
    {
        DispatchScheduleEntry entry = new(1, 600, 100, 600);
        EventDelivery.HasOverlap(entry, [entry, new(1, 900, 100, 600)]).ShouldBeTrue();
        EventDelivery.HasOverlap(entry, [entry, new(2, 900, 100, 600), new(1, 1200, 100, 600)]).ShouldBeFalse();
    }

    private static MeterInterval Meter(long start, double imported) =>
        new() { HomeId = 10, IntervalStartSeconds = start, IntervalDurationSeconds = 300, ImportKwh = imported };
}
