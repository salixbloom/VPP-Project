using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Weather.Tests;

public sealed class WeatherEngineTests
{
    [Fact]
    [Trait("Category", "Determinism")]
    public void One_weather_sample_per_second_precedes_device_control_across_regions()
    {
        City city = new TestCityBuilder()
            .WithTransformer(circuit: 0, homeCount: 1)
            .WithTransformer(circuit: 1, homeCount: 1)
            .WithDevice(DeviceKind.SolarPv, [0, 1])
            .Build();
        WeatherTrace trace = new([new(0, 10f), new(2, 14f)], [new(0, 0f), new(2, 1000f)]);
        CountingSource serialSource = new(trace);
        CountingSource parallelSource = new(trace);
        SimState serial = new(city);
        SimState parallel = new(city);
        ReferenceEngine one = new(serial, maxDegreeOfParallelism: 1, weather: serialSource);
        ReferenceEngine two = new(parallel, maxDegreeOfParallelism: 2, weather: parallelSource);

        one.Step();
        two.Step();
        serial.HomeNetKw.ToArray().ShouldBe([0f, 0f]);
        parallel.HomeNetKw.ToArray().ShouldBe([0f, 0f]);

        one.Step();
        two.Step();
        serial.OutdoorC.ShouldBe(12f);
        serial.IrradianceWPerM2.ShouldBe(500f);
        serial.HomeNetKw.ToArray().ShouldAllBe(kw => kw < 0f);
        parallel.HomeNetKw.ToArray().ShouldBe(serial.HomeNetKw.ToArray());
        parallel.SubstationNetKw.ToArray().ShouldBe(serial.SubstationNetKw.ToArray());

        serialSource.Queries.ShouldBe([0L, 1L]);
        parallelSource.Queries.ShouldBe([0L, 1L]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_missing_weather_second_stops_before_advancing_or_mutating_the_city()
    {
        City city = new TestCityBuilder().WithTransformer(circuit: 0, homeCount: 1).Build();
        WeatherTrace trace = new([new(0, 12f)], [new(0, 250f)]);
        SimState state = new(city);
        ReferenceEngine engine = new(state, weather: trace);
        engine.Step();
        float temperature = state.HomeIndoorC[0];

        Should.Throw<ArgumentOutOfRangeException>(() => engine.Step());
        state.SimTimeSeconds.ShouldBe(1);
        state.OutdoorC.ShouldBe(12f);
        state.IrradianceWPerM2.ShouldBe(250f);
        state.HomeIndoorC[0].ShouldBe(temperature);
    }

    private sealed class CountingSource(IWeatherSource trace) : IWeatherSource
    {
        internal List<long> Queries { get; } = [];

        public WeatherSample Sample(long simTimeSeconds)
        {
            Queries.Add(simTimeSeconds);
            return trace.Sample(simTimeSeconds);
        }
    }
}
