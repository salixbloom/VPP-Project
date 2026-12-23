using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Sim.Host.Tests;

/// <summary>Holding the requested speed when sleeps overrun (decision 0083).</summary>
[Trait("Category", "Unit")]
public sealed class StepPacerTests
{
    // Windows wakes sleepers on a tick of about 15.6 ms, whatever they asked for.
    private const double TickMs = 15.625;

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(100)]
    [InlineData(500)]
    public void Coarse_timers_do_not_slow_the_run(double speed) =>
        AchievedSpeed(speed, workMs: 1).ShouldBe(speed, speed * 0.02);

    [Fact]
    public void A_machine_that_cannot_keep_up_runs_flat_out() =>
        AchievedSpeed(60, workMs: 25).ShouldBe(40, 0.5);

    [Fact]
    public void Lateness_beyond_the_limit_is_forgiven_rather_than_rushed()
    {
        FakeTimeProvider clock = new();
        StepPacer pacer = new(clock);
        pacer.AfterStep(10).ShouldBe(TimeSpan.FromMilliseconds(100));

        clock.Advance(TimeSpan.FromSeconds(30));
        pacer.AfterStep(10).ShouldBe(TimeSpan.Zero);
        pacer.AfterStep(10).ShouldBe(TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public void Pausing_and_changing_speed_start_a_new_schedule()
    {
        FakeTimeProvider clock = new();
        StepPacer pacer = new(clock);
        pacer.AfterStep(10);
        clock.Advance(TimeSpan.FromMilliseconds(400));
        pacer.AfterStep(2).ShouldBe(TimeSpan.FromMilliseconds(500));

        clock.Advance(TimeSpan.FromMilliseconds(900));
        pacer.Reset();
        pacer.AfterStep(2).ShouldBe(TimeSpan.FromMilliseconds(500));
        pacer.AfterStep(0).ShouldBe(TimeSpan.Zero);
    }

    private static double AchievedSpeed(double speed, double workMs)
    {
        FakeTimeProvider clock = new();
        StepPacer pacer = new(clock);
        long started = clock.GetTimestamp();
        const int Steps = 2000;
        for (int step = 0; step < Steps; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(workMs));
            double wait = pacer.AfterStep(speed).TotalMilliseconds;
            if (wait > 0)
            {
                double now = clock.GetElapsedTime(started).TotalMilliseconds;
                double wake = Math.Ceiling((now + wait) / TickMs) * TickMs;
                clock.Advance(TimeSpan.FromMilliseconds(wake - now));
            }
        }

        return Steps / clock.GetElapsedTime(started).TotalSeconds;
    }
}
