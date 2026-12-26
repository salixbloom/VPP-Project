using Shouldly;
using Xunit;

namespace Vpp.Ingest.Tests;

public sealed class GridReliefTests
{
    private static GridNotice Notice(params float[] expected) =>
        new() { Reason = "test", GridKwPerHome = 3, ExpectedKwPerHome = expected };

    [Fact]
    [Trait("Category", "Analytical")]
    public void A_call_covers_every_hour_expected_to_pass_the_safe_share()
    {
        // 85% of 3 kW is 2.55 kW a home. Hours 1 to 3 span the two peaks, and the higher one is 0.45 kW over.
        ReliefPlan plan = ReliefPlan.For(Notice(1f, 2.8f, 2f, 3f, 1f), homes: 100, usableKwh: 1000, ratedKw: 500)!;
        plan.StartSeconds.ShouldBe(3600);
        plan.DurationSeconds.ShouldBe(3u * 3600);
        plan.TargetKw.ShouldBe(45f, 0.01f);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void No_call_is_planned_when_the_forecast_expects_no_need() =>
        ReliefPlan.For(Notice(1f, 2.5f, 2f), 100, 1000, 500).ShouldBeNull();

    [Fact]
    [Trait("Category", "Conservation")]
    public void A_call_never_commits_more_energy_or_power_than_the_batteries_have()
    {
        for (double usable = 0; usable <= 400; usable += 25)
        {
            for (double rated = 0; rated <= 60; rated += 10)
            {
                if (ReliefPlan.For(Notice(1f, 2.8f, 2f, 3f, 1f), 100, usable, rated) is { } plan)
                {
                    ((double)plan.TargetKw).ShouldBeLessThanOrEqualTo(rated + 0.001);
                    (plan.TargetKw * plan.DurationSeconds / 3600.0).ShouldBeLessThanOrEqualTo(usable + 0.001);
                }
            }
        }
    }

    [Theory]
    [Trait("Category", "Property")]
    [InlineData(0L, 5f)] // Plenty spare overnight: full power.
    [InlineData(3600L, 2.75f)] // 0.55 kW spare for each of 100 homes, shared by 20 batteries.
    [InlineData(7200L, 0f)] // None spare.
    [InlineData(999_999L, 0f)] // Past the forecast, its last hour stands.
    public void Charging_uses_only_what_the_circuit_can_spare(long now, float expected) =>
        ReliefPlan.ChargeKw(Notice(0.5f, 2f, 2.9f), homes: 100, batteries: 20, now, ratedKw: 5).ShouldBe(expected, 0.001f);

    [Fact]
    [Trait("Category", "Analytical")]
    public void A_battery_is_metered_at_its_own_terminals_and_only_during_the_call()
    {
        BatteryCallMeter meter = new();
        meter.Begin([7], 3600, 7200);
        meter.Observe(7, 3590, -9f);
        for (long time = 3600; time < 7300; time += 60)
        {
            // 4 kW for half the hour, then charging, which is not delivery.
            meter.Observe(7, time, time < 5400 ? -4f : 2f);
        }

        (double kwh, bool complete) = meter.Read(7, 3600);
        complete.ShouldBeTrue();
        // The call's first reading comes a minute in, and the minute before it is not credited.
        kwh.ShouldBe(4 * (1800 - 60) / 3600.0, 1e-9);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Silence_earns_nothing_and_an_unknown_battery_is_incomplete()
    {
        BatteryCallMeter meter = new();
        meter.Begin([1], 0, 3600);
        meter.Observe(1, 10, -5f);
        meter.Observe(1, 10 + BatteryCallMeter.MaximumGapSeconds + 1, -5f);
        meter.Read(1, 0).ShouldBe((0d, false));
        meter.Read(2, 0).ShouldBe((0d, false));
    }

    [Fact]
    [Trait("Category", "Conservation")]
    public void Calls_one_after_another_never_count_the_same_energy_twice()
    {
        BatteryCallMeter meter = new();
        meter.Begin([1], 0, 900);
        meter.Begin([1], 900, 1800);
        for (long time = 0; time <= 1800; time += 30)
        {
            meter.Observe(1, time, -6f);
        }

        double total = meter.Read(1, 0).Kwh + meter.Read(1, 900).Kwh;
        total.ShouldBeLessThanOrEqualTo(6 * 1800 / 3600.0);
        total.ShouldBeGreaterThan(6 * 1700 / 3600.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_notice_with_a_missing_limit_or_a_misspelled_field_is_refused()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"reason":"x","gridKwPerHome":0,"expectedKwPerHome":[1]}""");
            Should.Throw<FormatException>(() => GridNotice.Load(path));
            File.WriteAllText(path, """{"reason":"x","gridKwPerHome":3,"expectedKwPerHome":[1],"acessUsdPerDay":1}""");
            Should.Throw<System.Text.Json.JsonException>(() => GridNotice.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
