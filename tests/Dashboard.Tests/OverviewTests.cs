using System.Net;
using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

/// <summary>The status bar, the Overview page and what feeds them (decision 0081).</summary>
[Trait("Category", "Unit")]
public sealed class OverviewTests : Bunit.BunitContext
{
    private const long Hour = 3600;
    private static readonly SimClock FiveAm = new(new DateTime(2024, 7, 15, 5, 0, 0));
    private static readonly SimControlStatusDto Running = new(false, false, 60);

    public OverviewTests() => JSInterop.Mode = JSRuntimeMode.Loose;

    [Fact]
    public void Clock_shows_local_time_names_later_days_and_falls_back_to_sim_seconds()
    {
        FiveAm.At(0).ShouldBe("5:00 AM");
        FiveAm.At(16 * Hour).ShouldBe("9:00 PM");
        FiveAm.At(20 * Hour).ShouldBe("Tue 1:00 AM");
        SimClock.None.At(54_000).ShouldBe("sim second 54000");
        SimClock.Length(Hour).ShouldBe("1 h");
        SimClock.Length(61).ShouldBe("2 min");
        SimClock.Length(9 * Hour + 300).ShouldBe("9 h 05 min");
    }

    [Fact]
    public void Calls_run_active_then_next_up_then_most_recent()
    {
        LiveEventFeedDto feed = Feed(8000, Call(100, "Measured"), Call(900, "Refused"), Call(50_000, "Scheduled"), Call(7200, "Active"), Call(10_800, "Scheduled"));

        VppCalls.Ordered(feed).Select(call => call.TriggerSimTimeSeconds).ShouldBe([7200L, 10_800, 50_000, 900, 100]);
        VppCalls.Ordered(null).ShouldBeEmpty();
        (Call(100, "Measured") with { MeasuredKw = 150 }).Result().ShouldBe("Measured · 75% of target");
    }

    [Fact]
    public void A_healthy_city_has_no_problems() =>
        CityStatus.Problems(City(Mix(vppKw: 195), Feed(8000, Call(7200, "Active"))), Running, false).ShouldBeEmpty();

    [Fact]
    public void Each_kind_of_trouble_is_named()
    {
        CityState healthy = City(Mix(), Feed(8000));
        Only(healthy, null, silent: true).ShouldBe("The simulation is not responding");
        Only(healthy with { Silent = ["VPP service"] }, Running).ShouldBe("The VPP service is not responding");
        Only(healthy with { Stalled = true }, Running).ShouldBe("Readings have stopped updating");
        Only(healthy with { Stalled = true }, Running with { CommsOutage = true }).ShouldContain("Communications outage");
        Only(City(Mix(reporting: 90), Feed(8000)), Running).ShouldBe("10 of 100 devices are not reporting");
        Only(City(Mix() with { ConstrainedCircuits = [2] }, Feed(8000)), Running).ShouldBe("Circuit 2 is overloaded");
        Only(City(Mix(vppKw: 120), Feed(8000, Call(7200, "Active"))), Running).ShouldBe("The VPP is 80 kW short of its target");
        Only(City(Mix(), Feed(8000, Call(7200, "Refused"))), Running).ShouldBe("A call on circuit 1 was not delivered");
    }

    [Fact]
    public void Normal_situations_raise_no_alarm()
    {
        // A paused or finished run stands still, batteries need time to ramp up, and old refusals are history.
        CityState stalled = City(Mix(), Feed(8000)) with { Stalled = true };
        CityStatus.Problems(stalled, Running with { Paused = true }, false).ShouldBeEmpty();
        CityStatus.Problems(stalled, Running with { CompletedAtSeconds = 8000 }, false).ShouldBeEmpty();
        CityStatus.Problems(City(Mix(vppKw: 0), Feed(7260, Call(7200, "Active"))), Running, false).ShouldBeEmpty();
        CityStatus.Problems(City(Mix(), Feed(80_000, Call(7200, "Refused"))), Running, false).ShouldBeEmpty();
        CityStatus.Problems(City(Mix(reporting: 99), Feed(8000)), Running, false).ShouldBeEmpty();
    }

    [Fact]
    public void Supply_always_covers_use_and_surplus_shows_above_it()
    {
        PowerSample evening = PowerSample.From(Mix(usedKw: 500, vppKw: 200));
        evening.GridKw.ShouldBe(300);
        DayChartModel.Total(evening).ShouldBe(500);

        PowerSample noon = new(0, 100, 250, 0, 0);
        noon.GridKw.ShouldBe(0);
        DayChartModel.Total(noon).ShouldBe(250);
    }

    [Fact]
    public void Chart_covers_the_day_so_far_and_the_calls_still_to_come()
    {
        PowerSample[] history = [.. Enumerable.Range(0, 200).Select(i => new PowerSample(i * 60, 400 + i, 50, 0, 0))];
        DayChartModel model = DayChartModel.Build(history, Feed(12_000, Call(50_000, "Scheduled"), Call(500_000, "Scheduled")))!;

        model.Start.ShouldBe(0);
        model.End.ShouldBe(53_600);
        model.Calls.ShouldHaveSingleItem().Call.TriggerSimTimeSeconds.ShouldBe(50_000);
        model.MaxKw.ShouldBeGreaterThanOrEqualTo(599);
        model.Points.ShouldAllBe(point => point.X >= DayChartModel.Left && point.X <= DayChartModel.Right);
        model.Points.Select(point => point.X).ShouldBeInOrder();
        model.Hours(FiveAm).ShouldAllBe(time => FiveAm.Local(time)!.Value.Minute == 0);
        DayChartModel.Build(history[..1], null).ShouldBeNull();
    }

    [Theory]
    [InlineData(0.8, 1)]
    [InlineData(1.7, 2)]
    [InlineData(23, 25)]
    [InlineData(260, 500)]
    [InlineData(700, 1000)]
    public void Axis_steps_are_round_numbers(double raw, double expected) =>
        DayChartModel.NiceStep(raw).ShouldBe(expected, 1e-9);

    [Fact]
    public async Task Monitor_keeps_the_whole_run_and_starts_over_after_a_restart()
    {
        using CityMonitor monitor = new(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.ServiceUnavailable, "")));
        for (int time = 1; time <= 5000; time++)
        {
            monitor.Record(Mix() with { SimTimeSeconds = time });
        }

        await monitor.PollAsync(Xunit.TestContext.Current.CancellationToken);
        monitor.State.History.Count.ShouldBeInRange(CityMonitor.MaxSamples / 2, CityMonitor.MaxSamples);
        monitor.State.History[0].SimTimeSeconds.ShouldBe(1);
        monitor.State.History[^1].SimTimeSeconds.ShouldBeGreaterThan(4980);
        monitor.State.Silent.ShouldBe(["VPP service", "market service"]);

        monitor.Record(Mix() with { SimTimeSeconds = 5 });
        await monitor.PollAsync(Xunit.TestContext.Current.CancellationToken);
        monitor.State.History.ShouldHaveSingleItem().SimTimeSeconds.ShouldBe(5);
    }

    [Fact]
    public void Chart_and_history_remember_how_much_sun_got_through()
    {
        using CityMonitor monitor = new(new BackendClient(new FakeHttpClientFactory(HttpStatusCode.ServiceUnavailable, "")));
        monitor.Record(Mix() with { SimTimeSeconds = 7200 }, 20);
        monitor.Record(Mix() with { SimTimeSeconds = 7260 }, 40);

        monitor.History.Select(sample => sample.SunPercent).ShouldBe([20d, 40d]);

        PowerSample[] history = [new(7200, 1, 1, 0, 0, 20), new(7201, 1, 1, 0, 0, 40), new(7300, 1, 1, 0, 0)];
        DayChartModel model = DayChartModel.Build(history, null)!;
        model.Points[0].Power.SunPercent.ShouldBe(30);
        model.Points[^1].Power.SunPercent.ShouldBeNull();
    }

    [Fact]
    public void Status_bar_names_the_sky_and_mentions_sunlight_only_by_day()
    {
        SkyStatusDto sky = new("BrokenCloud", 0, 100, 54, 1, "AA==");
        Bar(600).ShouldContain("Broken cloud · 54% sun");
        Bar(0).ShouldContain("Broken cloud");
        Bar(0).ShouldNotContain("sun");

        string Bar(float irradiance) => Render<StatusBar>(parameters => parameters.AddCascadingValue(FiveAm)
            .Add(p => p.City, City(Mix(), Feed(8000)))
            .Add(p => p.Control, Running with { Sky = sky, Weather = new LiveWeatherStatusDto(8000, 20, irradiance, -1, 0, 1) }))
            .Find("[data-bar=weather]").TextContent;
    }

    [Fact]
    public void Status_bar_leads_with_the_time_the_vpp_and_any_problem()
    {
        CityState city = City(Mix(vppKw: 200), Feed(8000, Call(7200, "Active")));
        IRenderedComponent<StatusBar> bar = Render<StatusBar>(parameters => parameters.AddCascadingValue(FiveAm)
            .Add(p => p.City, city).Add(p => p.Control, Running with { Weather = new(8000, 20, 0, -1, 0, 1) }));

        bar.Find("[data-bar=time]").TextContent.ShouldContain("Mon 7:13 AM");
        bar.Find("[data-bar=time]").TextContent.ShouldContain("Running · 60×");
        bar.Find("[data-bar=weather]").TextContent.ShouldContain("68 °F");
        bar.Find("[data-bar=vpp]").TextContent.ShouldContain("VPP supplying 200 of 200 kW");
        bar.Find("[data-bar=vpp]").TextContent.ShouldContain("47 min left");
        bar.Find("[data-bar=health]").TextContent.ShouldContain("All good");

        bar.Render(parameters => parameters.Add(p => p.City, City(Mix(), Feed(8000, Call(43_200, "Scheduled"))))
            .Add(p => p.Problems, ["Circuit 2 is overloaded", "Another"]));
        bar.Find("[data-bar=vpp]").TextContent.ShouldContain("Next call 5:00 PM");
        bar.Find("[data-bar=health]").TextContent.ShouldContain("Circuit 2 is overloaded");
        bar.Find("[data-bar=health]").TextContent.ShouldContain("1 more");
    }

    [Fact]
    public void Overview_shows_the_call_the_figures_and_the_chart()
    {
        CityState city = City(Mix(vppKw: 150) with { EnrolledStoredKwh = 30, EnrolledCapacityKwh = 40 }, Feed(8000, Call(7200, "Active"))) with
        {
            AvailableKw = 984,
            Earnings = new(12.5m, 10m, 1),
            History = [new(7000, 400, 0, 0, 0), new(8000, 500, 0, 150, 0)],
        };
        IRenderedComponent<Overview> view = Render<Overview>(parameters => parameters.AddCascadingValue(FiveAm).Add(p => p.City, city));

        view.Find(".vpp-card").TextContent.ShouldContain("until 8:00 AM");
        string figures = view.Find(".overview-figures").TextContent;
        figures.ShouldContain("984 kW");
        figures.ShouldContain("75%");
        figures.ShouldContain("Peak 500 kW at 7:13 AM");
        figures.ShouldContain("$12.50");
        view.FindAll(".day-chart .band").Count.ShouldBe(4);
        view.FindAll(".day-chart rect.call.active").Count.ShouldBe(1);
    }

    [Fact]
    public void Overview_renders_before_any_data_arrives()
    {
        IRenderedComponent<Overview> view = Render<Overview>(parameters => parameters.Add(p => p.City, CityState.Empty));

        view.Markup.ShouldContain("VPP on standby");
        view.Markup.ShouldContain("Collecting the first readings");
        view.Markup.ShouldContain("No calls are scheduled");
    }

    private static string Only(CityState city, SimControlStatusDto? control, bool silent = false) =>
        CityStatus.Problems(city, control, silent).ShouldHaveSingleItem();

    private static CityState City(PowerMixDto mix, LiveEventFeedDto feed) => CityState.Empty with { Mix = mix, Events = feed };

    private static PowerMixDto Mix(double usedKw = 500, double vppKw = 0, int reporting = 100) => new(8000,
        [new("BaseLoad", usedKw, 0, 50, Math.Min(50, reporting)), new("Battery", 0, vppKw, 50, reporting - Math.Min(50, reporting), vppKw, vppKw > 0 ? 10 : 0, 40)]);

    private static LiveEventFeedDto Feed(long now, params LiveEventDto[] calls) => new("RtoBaaja2108", now, calls);

    private static LiveEventDto Call(long start, string status) =>
        new(1, start, 200, 3600, status, null, null, null, 0, 0, 0, 0, null, null);
}
