using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Weather.Tests;

/// <summary>Clouds and the sunlight that gets past them (decision 0082).</summary>
public sealed class SkyTests
{
    private const int Side = 20;
    private const long Day = 86_400;

    [Theory]
    [InlineData(SkyKind.Clear, 1f, 1f)]
    [InlineData(SkyKind.ThinCloud, 0.85f, 0.95f)]
    [InlineData(SkyKind.BrokenCloud, 0f, 1f)]
    [InlineData(SkyKind.OvercastLow, 0.20f, 0.45f)]
    [InlineData(SkyKind.OvercastMedium, 0.10f, 0.25f)]
    [InlineData(SkyKind.OvercastHigh, 0.05f, 0.10f)]
    [Trait("Category", "Property")]
    public void Each_sky_stays_inside_its_range(SkyKind kind, float low, float high)
    {
        foreach (ulong seed in new ulong[] { 1, 2, 77 })
        {
            float[] sun = [.. Samples(Build(kind, seed))];
            sun.ShouldAllBe(value => value >= low - 0.0001f && value <= high + 0.0001f);

            // Uses most of its range, rather than hovering in the middle of it.
            (sun.Max() - sun.Min()).ShouldBeGreaterThanOrEqualTo(0.7f * (high - low));
        }
    }

    [Fact]
    [Trait("Category", "Statistical")]
    public void Broken_cloud_has_full_shade_and_full_sun_at_once_and_covers_about_half_the_day()
    {
        foreach (ulong seed in new ulong[] { 1, 2, 77 })
        {
            Sky sky = Build(SkyKind.BrokenCloud, seed);
            float[] sun = [.. Samples(sky)];
            sun.Average().ShouldBeInRange(0.35f, 0.65f);
            (sun.Count(value => value == 0f) / (double)sun.Length).ShouldBeGreaterThan(0.2);
            (sun.Count(value => value == 1f) / (double)sun.Length).ShouldBeGreaterThan(0.2);

            // Most moments have both a fully shaded and a fully lit home somewhere in the city.
            int mixed = Enumerable.Range(0, 144).Count(step =>
            {
                float[] now = [.. Homes().Select(home => sky.SunFraction(home, step * 600L))];
                return now.Min() == 0f && now.Max() == 1f;
            });
            mixed.ShouldBeGreaterThan(100);
        }
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Thin_cloud_is_steady_and_broken_cloud_is_not()
    {
        LargestSwing(SkyKind.ThinCloud).ShouldBeLessThan(0.05f);
        LargestSwing(SkyKind.BrokenCloud).ShouldBe(1f, 0.01f);

        // The most one home's sunlight moves within ten minutes.
        static float LargestSwing(SkyKind kind)
        {
            Sky sky = Build(kind);
            return Enumerable.Range(0, 144).Max(step =>
                Math.Abs(sky.SunFraction(210, step * 600L) - sky.SunFraction(210, (step + 1) * 600L)));
        }
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Shadows_arrive_over_seconds_rather_than_switching_homes_off()
    {
        Sky sky = Build(SkyKind.BrokenCloud);
        for (long time = 0; time < 7200; time++)
        {
            Math.Abs(sky.SunFraction(210, time + 1) - sky.SunFraction(210, time)).ShouldBeLessThan(0.2f);
        }
    }

    [Fact]
    [Trait("Category", "Analytical")]
    public void A_new_sky_moves_in_over_five_minutes_and_a_later_plan_still_takes_over()
    {
        Sky sky = new(1, [0.5f], [0.5f], 1.5f, [new SkyChange(1000, SkyKind.OvercastHigh), new SkyChange(5000, SkyKind.Clear)]);

        sky.SunFraction(0, 999).ShouldBe(1f);
        sky.SunFraction(0, 1000).ShouldBe(1f);
        sky.SunFraction(0, 1150).ShouldBe((1f + Heavy(1150)) / 2f, 0.0001f);
        sky.SunFraction(0, 1300).ShouldBe(Heavy(1300));
        sky.KindAt(1000).ShouldBe(SkyKind.OvercastHigh);

        // An operator clears the sky while the overcast is still half way in: no jump.
        sky.Change(new SkyChange(1150, SkyKind.Clear));
        sky.SunFraction(0, 1150).ShouldBe((1f + Heavy(1150)) / 2f, 0.0001f);
        sky.SunFraction(0, 1450).ShouldBe(1f);
        sky.Change(new SkyChange(2000, SkyKind.OvercastHigh));
        sky.SunFraction(0, 4000).ShouldBe(Heavy(4000));
        sky.SunFraction(0, 5300).ShouldBe(1f);

        static float Heavy(long time) => new Sky(1, [0.5f], [0.5f], 1.5f, [new SkyChange(0, SkyKind.OvercastHigh)]).SunFraction(0, time);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [Trait("Category", "Determinism")]
    public void Homes_get_different_sunlight_and_both_engines_agree_on_it(int threads)
    {
        SimState reference = new(SolarCity());
        SimState eventDriven = new(reference.City);
        ReferenceEngine first = new(reference, maxDegreeOfParallelism: 1, weather: Weather());
        EventDrivenEngine second = new(eventDriven, maxDegreeOfParallelism: threads, weather: Weather());
        bool differed = false;
        for (int step = 1; step <= 600; step++)
        {
            first.Step();
            second.AdvanceTo(step);
            eventDriven.HomeNetKw.ToArray().ShouldBe(reference.HomeNetKw.ToArray());
            differed |= SolarShares(reference).Distinct().Count() > 1;
        }

        differed.ShouldBeTrue();

        CloudyWeather Weather() => new(new Sky(3, [.. Homes().Take(60).Select(X)], [.. Homes().Take(60).Select(Y)], 3f, [new SkyChange(0, SkyKind.BrokenCloud)]));
    }

    [Fact]
    [Trait("Category", "Analytical")]
    public void Solar_output_is_the_clear_output_times_the_homes_share_of_sunlight()
    {
        SimState clear = Run(SkyKind.Clear);
        SolarShares(clear).ShouldAllBe(kw => kw > 0);
        Between(SkyKind.ThinCloud, 0.849, 0.951);
        Between(SkyKind.OvercastHigh, 0.049, 0.101);

        void Between(SkyKind kind, double low, double high) => SolarShares(Run(kind)).Zip(SolarShares(clear))
            .ShouldAllBe(pair => pair.First / pair.Second > low && pair.First / pair.Second < high);

        static SimState Run(SkyKind kind)
        {
            SimState state = new(SolarCity());
            new ReferenceEngine(state, weather: new CloudyWeather(new Sky(3, [.. Homes().Take(60).Select(X)],
                [.. Homes().Take(60).Select(Y)], 3f, [new SkyChange(0, kind)]))).Step();
            return state;
        }
    }

    // Solar power as a share of each array's size, positive while generating.
    private static double[] SolarShares(SimState state)
    {
        int index = state.City.Devices.ToList().FindIndex(table => table.Kind == DeviceKind.SolarPv);
        float[] size = state.City.Devices[index].MaxDischargeKw.ToArray();
        return [.. state.Devices[index].PowerKw.ToArray().Select((kw, row) => Math.Round(-kw / (double)size[row], 5))];
    }

    private static City SolarCity() => new TestCityBuilder().WithTransformer(0, 30).WithTransformer(1, 30)
        .WithDevice(DeviceKind.SolarPv, Enumerable.Range(0, 60)).Build();

    private static Sky Build(SkyKind kind, ulong seed = 1) =>
        new(seed, [.. Homes().Select(X)], [.. Homes().Select(Y)], 6f, [new SkyChange(0, kind)]);

    private static IEnumerable<int> Homes() => Enumerable.Range(0, Side * Side);
    private static float X(int home) => (home % Side + 0.5f) / Side;
    private static float Y(int home) => (home / Side + 0.5f) / Side;

    private static IEnumerable<float> Samples(Sky sky)
    {
        for (long time = 0; time < Day; time += 900)
        {
            foreach (int home in Homes())
            {
                yield return sky.SunFraction(home, time);
            }
        }
    }

    private sealed class CloudyWeather(Sky sky) : IWeatherSource, ILocalSunlight
    {
        public WeatherSample Sample(long simTimeSeconds) => new(20f, 500f);
        public float SunFraction(int home, long simTimeSeconds) => sky.SunFraction(home, simTimeSeconds);
    }
}
