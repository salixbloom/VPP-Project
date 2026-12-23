using Shouldly;
using Sim.Host;
using Xunit;

namespace Sim.Host.Tests;

[Trait("Category", "Unit")]
public sealed class SimControlStateTests
{
    [Fact]
    public void Weather_commands_are_validated_and_latest_request_is_taken_once()
    {
        SimControlState control = new();
        control.RequestHeatSpike().ShouldBeFalse();
        control.SetUnpaced().ShouldBeFalse();
        control.EnableHeatSpike();
        control.RequestWeather(new WeatherAdjustment(31, 1, 60)).ShouldBeFalse();
        control.RequestWeather(new WeatherAdjustment(5, 0.5f, 1800)).ShouldBeTrue();
        control.HeatSpikePending.ShouldBeTrue();
        control.TakeWeatherRequest().ShouldBe(new WeatherAdjustment(5, 0.5f, 1800));
        control.TakeWeatherRequest().ShouldBeNull();
        control.RequestWeather(WeatherAdjustment.Clear).ShouldBeTrue();
        control.TakeWeatherRequest().ShouldBe(WeatherAdjustment.Clear);
        control.SetUnpaced().ShouldBeTrue();
        control.SpeedMultiplier.ShouldBe(0);
    }

    [Fact]
    public void A_run_is_complete_only_once_its_final_sim_second_is_reported()
    {
        SimControlState control = new();
        control.Completed.ShouldBeFalse();
        control.CompletedAtSeconds.ShouldBe(-1);

        control.ReportCompleted(2400);

        control.Completed.ShouldBeTrue();
        control.CompletedAtSeconds.ShouldBe(2400);
    }

    [Fact]
    public void Starts_running_at_normal_speed_with_no_outage()
    {
        SimControlState control = new();

        control.Paused.ShouldBeFalse();
        control.CommsOutage.ShouldBeFalse();
        control.SpeedMultiplier.ShouldBe(1.0);
    }

    [Fact]
    public void Pause_and_resume_toggle_independently_of_everything_else()
    {
        SimControlState control = new();

        control.Pause();
        control.Paused.ShouldBeTrue();

        control.Resume();
        control.Paused.ShouldBeFalse();
    }

    [Fact]
    public void Comms_outage_starts_and_ends_independently_of_pause()
    {
        SimControlState control = new();

        control.StartCommsOutage();
        control.CommsOutage.ShouldBeTrue();
        control.Paused.ShouldBeFalse();

        control.EndCommsOutage();
        control.CommsOutage.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.0)]
    [InlineData(10.0)]
    [InlineData(100.0)]
    [InlineData(0.1)]
    public void A_speed_within_range_is_accepted(double multiplier)
    {
        SimControlState control = new();

        control.SetSpeed(multiplier);

        control.SpeedMultiplier.ShouldBe(multiplier);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(100.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void An_out_of_range_speed_is_rejected_and_leaves_the_prior_speed_in_effect(double multiplier)
    {
        SimControlState control = new();
        control.SetSpeed(5.0);

        Should.Throw<ArgumentOutOfRangeException>(() => control.SetSpeed(multiplier));

        control.SpeedMultiplier.ShouldBe(5.0);
    }
}
