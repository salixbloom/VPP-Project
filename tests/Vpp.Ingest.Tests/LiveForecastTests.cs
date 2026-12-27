using Contracts.V1;
using Shouldly;
using Vpp.Dispatch;
using Vpp.Fleet;
using Vpp.Pooling;
using Vpp.Rules;
using Xunit;

namespace Vpp.Ingest.Tests;

[Trait("Category", "Unit")]
public sealed class LiveForecastTests
{
    [Fact]
    public void Available_capacity_depends_on_energy_above_the_reserve_floor()
    {
        DeviceRegistry registry = new();
        Registry roster = new() { RunId = 1 };
        FleetState fleet = new(registry);
        for (uint id = 1; id <= 24; id++)
        {
            roster.Homes.Add(new HomeInfo { HomeId = id, CircuitId = 1 });
            roster.Devices.Add(new DeviceInfo
            {
                DeviceId = id,
                HomeId = id,
                Kind = DeviceKind.Battery,
                CapacityKwh = 13.5,
                ReserveFloorFraction = 0.2f,
                MaxDischargeKw = 5,
                Enrolled = true,
            });
        }

        registry.Load(roster);
        PoolingEngine pooling = new(registry, fleet, new CircuitConstraintTracker());
        LiveForecast forecast = Forecast(registry, fleet, new ClockTracker(), RulesProfile.RtoBaaja2108);
        foreach (DeviceInfo device in roster.Devices)
        {
            fleet.Record(new DeviceReading { DeviceId = device.DeviceId, SimTimeSeconds = 60 });
        }

        pooling.BuildPools(60, RulesProfile.RtoBaaja2108).Single().IsPoolable.ShouldBeTrue();
        forecast.OnClockAdvanced(60);
        forecast.Snapshot().Series.Single(series => series.CircuitId == 1).Points.Single().ActualKw.ShouldBe(0);
        foreach (DeviceInfo device in roster.Devices)
        {
            fleet.Record(new DeviceReading { DeviceId = device.DeviceId, SimTimeSeconds = 120, StateOfChargeFraction = 0.8f });
        }

        forecast.OnClockAdvanced(120);
        forecast.Snapshot().Series.Single(series => series.CircuitId == 1).Points[^1].ActualKw.ShouldBe(120);

        // Readings for second 181 arrive just before the clock message for second 180 is handled.
        foreach (DeviceInfo device in roster.Devices)
        {
            fleet.Record(new DeviceReading { DeviceId = device.DeviceId, SimTimeSeconds = 181, StateOfChargeFraction = 0.8f });
        }

        forecast.OnClockAdvanced(180);
        forecast.Snapshot().Series.Single(series => series.CircuitId == 1).Points.Single(point => point.SimTimeSeconds == 180).ActualKw.ShouldBe(120);
    }

    [Fact]
    public void Without_market_access_capacity_comes_from_the_utility_candidates()
    {
        DeviceRegistry registry = new();
        registry.Load(new Registry
        {
            RunId = 1,
            Homes = { new HomeInfo { HomeId = 1, CircuitId = 1 } },
            Devices =
            {
                new DeviceInfo
                {
                    DeviceId = 1,
                    HomeId = 1,
                    Kind = DeviceKind.Battery,
                    CapacityKwh = 13.5,
                    ReserveFloorFraction = 0.2f,
                    MaxDischargeKw = 5,
                    Enrolled = true,
                },
            },
        });
        FleetState fleet = new(registry);
        ClockTracker clock = new();
        LiveForecast forecast = Forecast(registry, fleet, clock, RulesProfile.SpokaneToday);
        clock.Advanced += forecast.OnClockAdvanced;
        fleet.Record(new DeviceReading { DeviceId = 1, SimTimeSeconds = 60, StateOfChargeFraction = 0.8f });

        // No pool is ever eligible under this profile, so only the candidates can supply the 5 kW.
        clock.Advance(60);

        forecast.Snapshot().Series.Single(series => series.CircuitId == 1).Points.Single().ActualKw.ShouldBe(5);
    }

    [Fact]
    public void Issued_forecast_is_preserved_when_the_actual_observation_arrives()
    {
        DeviceRegistry registry = new();
        FleetState fleet = new(registry);
        LiveForecast forecast = Forecast(registry, fleet, new ClockTracker(), RulesProfile.RtoBaaja2108);

        for (int i = 1; i <= 8; i++)
        {
            forecast.Observe(i * 60, new Dictionary<uint, ObservedCapacity> { [0] = new(i * 10, 200) });
        }

        AvailabilityPoint firstMatched = forecast.Snapshot().Series.Single().Points.Single(p => p.SimTimeSeconds == 480);
        firstMatched.IssuedAtSeconds.ShouldBe(180);
        firstMatched.P50Kw.ShouldBe(20);
        firstMatched.P90Kw.ShouldBe(12);
        firstMatched.ActualKw.ShouldBe(80);
        firstMatched.SampleCount.ShouldBe(3);
    }

    private static LiveForecast Forecast(DeviceRegistry registry, FleetState fleet, ClockTracker clock, RulesProfile profile)
    {
        EventHistory history = new();
        CircuitConstraintTracker constraints = new();
        PoolingEngine pooling = new(registry, fleet, constraints);
        return new(registry, fleet, history, pooling, profile,
            new MarketCandidates(registry, fleet, history, pooling, constraints, new HomeMapState(), clock, profile));
    }
}
