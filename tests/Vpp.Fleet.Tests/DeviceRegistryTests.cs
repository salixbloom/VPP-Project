using Contracts.V1;
using Shouldly;
using Vpp.Fleet;
using Xunit;

namespace Vpp.Fleet.Tests;

[Trait("Category", "Unit")]
public sealed class DeviceRegistryTests
{
    [Fact]
    public void An_empty_registry_knows_no_devices()
    {
        DeviceRegistry registry = new();

        registry.Find(1).ShouldBeNull();
        registry.RunId.ShouldBeNull();
    }

    [Fact]
    public void Loading_populates_lookup_and_run_id()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            RunId = 7,
            Devices =
            {
                new DeviceInfo { DeviceId = 1, Kind = DeviceKind.Battery, MaxDischargeKw = 5f },
                new DeviceInfo { DeviceId = 2, Kind = DeviceKind.SolarPv },
            },
        });

        registry.RunId.ShouldBe(7u);
        registry.Find(1)!.Kind.ShouldBe(DeviceKind.Battery);
        registry.Find(1)!.MaxDischargeKw.ShouldBe(5f);
        registry.Find(2)!.Kind.ShouldBe(DeviceKind.SolarPv);
        registry.Find(3).ShouldBeNull();
    }

    [Fact]
    public void Loading_again_replaces_the_registry_wholesale_rather_than_merging()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry { RunId = 1, Devices = { new DeviceInfo { DeviceId = 1 } } });

        registry.Load(new Registry { RunId = 2, Devices = { new DeviceInfo { DeviceId = 2 } } });

        registry.RunId.ShouldBe(2u);
        registry.Find(1).ShouldBeNull("the first run's devices must not survive a second load");
        registry.Find(2).ShouldNotBeNull();
    }

    [Fact]
    public void Loading_a_null_registry_throws()
    {
        DeviceRegistry registry = new();

        Should.Throw<ArgumentNullException>(() => registry.Load(null!));
    }

    [Fact]
    public void CircuitFor_resolves_through_the_devices_home()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Homes = { new HomeInfo { HomeId = 10, CircuitId = 3 } },
            Devices = { new DeviceInfo { DeviceId = 1, HomeId = 10 } },
        });

        registry.CircuitFor(1).ShouldBe(3u);
    }

    [Fact]
    public void CircuitFor_is_null_for_an_unknown_device_or_an_unknown_home()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            Devices = { new DeviceInfo { DeviceId = 1, HomeId = 999 } }, // home never published
        });

        registry.CircuitFor(1).ShouldBeNull("the device's home is not in the registry");
        registry.CircuitFor(2).ShouldBeNull("the device itself is not in the registry");
    }
}
