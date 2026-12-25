using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Vpp.Ingest.Storage;
using Xunit;

namespace Vpp.Ingest.Tests;

/// <summary>Which readings are stored (decision 0088).</summary>
public sealed class ReadingSelectorTests
{
    private const uint BaseLoad = 1;
    private const uint Battery = 2;
    private const uint SampledBaseLoad = 3;

    [Theory]
    [InlineData(0.05f)]
    [InlineData(0.5f)]
    [InlineData(4f)]
    [Trait("Category", "Property")]
    public void Steady_base_load_is_stored_once_a_minute_however_much_it_wobbles(float steadyKw)
    {
        ReadingSelector selector = Selector(ReadingStorage.Changes);

        // The extremes of the simulator's 15% noise, alternating every second, starting from each end.
        for (int start = 0; start < 2; start++)
        {
            int first = start;
            Enumerable.Range(0, 600).Count(second => selector.ShouldStore(
                Reading(BaseLoad, (start * 10_000) + second, steadyKw * ((second + first) % 2 == 0 ? 1.15f : 0.85f)), 1)).ShouldBe(10);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_real_change_in_base_load_is_stored_at_once()
    {
        ReadingSelector selector = Selector(ReadingStorage.Changes);
        selector.ShouldStore(Reading(BaseLoad, 0, 1f), 1).ShouldBeTrue();
        selector.ShouldStore(Reading(BaseLoad, 1, 1.3f), 1).ShouldBeFalse();
        selector.ShouldStore(Reading(BaseLoad, 2, 1.5f), 1).ShouldBeTrue();
        selector.ShouldStore(Reading(BaseLoad, 3, 0.9f), 1).ShouldBeTrue();

        // A new run starts its clock again.
        selector.ShouldStore(Reading(BaseLoad, 0, 0.9f), 1).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Other_devices_and_devices_not_yet_registered_are_always_stored()
    {
        ReadingSelector selector = Selector(ReadingStorage.Changes);
        for (int second = 0; second < 3; second++)
        {
            selector.ShouldStore(Reading(Battery, second, 1f), 1).ShouldBeTrue();
            selector.ShouldStore(Reading(999, second, 1f), 1).ShouldBeTrue();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_long_run_keeps_sampled_homes_vpp_calls_and_grid_limits()
    {
        CircuitConstraintTracker constraints = new();
        ReadingSelector selector = Selector(ReadingStorage.LongRun, constraints);
        selector.ShouldStore(Reading(Battery, 0, 1f), 1).ShouldBeFalse();
        selector.ShouldStore(Reading(Battery, 1, 1f, underDispatch: true), 1).ShouldBeTrue();

        selector.ShouldStore(Reading(SampledBaseLoad, 0, 1f), 1).ShouldBeTrue();
        selector.ShouldStore(Reading(SampledBaseLoad, 1, 1.1f), 1).ShouldBeFalse();

        constraints.Record(new GridConstraint { CircuitId = 1, Constrained = true });
        selector.ShouldStore(Reading(Battery, 2, 1f), 1).ShouldBeTrue();
        selector.ShouldStore(Reading(Battery, 2, 1f), 2).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Everything_can_still_be_stored_and_an_unknown_mode_is_refused()
    {
        ReadingSelector selector = Selector(ReadingStorage.All);
        selector.ShouldStore(Reading(BaseLoad, 0, 1f), 1).ShouldBeTrue();
        selector.ShouldStore(Reading(BaseLoad, 1, 1f), 1).ShouldBeTrue();

        ReadingSelector.Parse(null).ShouldBe(ReadingStorage.Changes);
        ReadingSelector.Parse("all").ShouldBe(ReadingStorage.All);
        ReadingSelector.Parse("long-run").ShouldBe(ReadingStorage.LongRun);
        Should.Throw<InvalidOperationException>(() => ReadingSelector.Parse("some"));
    }

    private static ReadingSelector Selector(ReadingStorage storage, CircuitConstraintTracker? constraints = null)
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            RunId = 1,
            Homes = { new HomeInfo { HomeId = 1, CircuitId = 1 }, new HomeInfo { HomeId = ReadingSelector.HomesPerSample, CircuitId = 1 } },
            Devices =
            {
                new DeviceInfo { DeviceId = BaseLoad, HomeId = 1, Kind = DeviceKind.BaseLoad },
                new DeviceInfo { DeviceId = Battery, HomeId = 1, Kind = DeviceKind.Battery },
                new DeviceInfo { DeviceId = SampledBaseLoad, HomeId = ReadingSelector.HomesPerSample, Kind = DeviceKind.BaseLoad },
            },
        });
        return new ReadingSelector(storage, registry, constraints ?? new CircuitConstraintTracker());
    }

    private static DeviceReading Reading(uint device, long time, float kw, bool underDispatch = false) =>
        new() { DeviceId = device, SimTimeSeconds = time, PowerKw = kw, UnderDispatch = underDispatch };
}
