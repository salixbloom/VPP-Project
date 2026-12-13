using System.Buffers.Binary;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Sim.Core.Thermal;
using Xunit;

namespace Sim.Core.Tests;

public sealed class HouseholdThermostatTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(8 * 3600, false)]
    [Trait("Category", "Unit")]
    public void Households_follow_their_own_schedule_across_local_weekend_boundary(int seconds, bool firstHeats)
    {
        using MemoryStream file = new();
        CityFile.Write(file, TwoHomes());
        file.Position = 0;
        City city = CityFile.Read(file);
        city.HomeThermostatIndex.ToArray().ShouldBe([0, 1]);

        // At the UTC start of Saturday it is still Friday in Spokane. After eight
        // hours the two houses choose their separate weekend temperatures.
        SimState state = new(city) { OutdoorC = 6f, SimTimeSeconds = seconds };
        state.HomeIndoorCWritable.AsSpan().Fill(20f);
        new ReferenceEngine(state, utcOffsetSeconds: -8 * 3600, epochDayUtc: DayOfWeek.Saturday).Step();

        int active = firstHeats ? 0 : 1;
        state.Devices[0].PowerKw[active].ShouldBeGreaterThan(0f);
        state.Devices[0].PowerKw[1 - active].ShouldBe(0f);
        state.HomeHvacMode[active].ShouldBe(HvacMode.Heating);
        state.HomeHvacMode[1 - active].ShouldBe(HvacMode.Off);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Rejects_a_home_thermostat_index_outside_the_binary_table()
    {
        using MemoryStream file = new();
        CityFile.Write(file, TwoHomes());
        byte[] bytes = file.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(bytes.Length - sizeof(int)), 2);
        using MemoryStream malformed = new(bytes);
        Should.Throw<CityFileFormatException>(() => CityFile.Read(malformed)).Message.ShouldContain("thermostat index");
    }

    private static City TwoHomes()
    {
        float[] high = Enumerable.Range(0, HourlyThermostat.ValuesPerDay).Select(i => i % 2 == 0 ? 22f : 25f).ToArray();
        float[] low = Enumerable.Range(0, HourlyThermostat.ValuesPerDay).Select(i => i % 2 == 0 ? 17f : 25f).ToArray();
        DeviceTable hvac = new(DeviceKind.HeatPump, [100, 101], [0, 1], [3f, 3f], [0f, 0f], [0, 0], [false, false]);
        return new City([1, 2], [0, 0], [0, 0], [0], [0], [new(0, 2)], [new(0, 2)], [hvac], 1,
            thermostats: [new(high, low), new(low, high)], homeThermostatIndex: [0, 1]);
    }
}
