using CsCheck;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Sim.Core;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// PLAN.md 0.5: "each clock mode advances correctly, driven by FakeTimeProvider". The wall clock
/// is injected, so nothing here sleeps or depends on real elapsed time (AGENTS.md bans both).
/// </summary>
[Trait("Category", "Unit")]
public class SimClockModeTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static (SimTimeProvider Sim, FakeTimeProvider Wall, SimClockDriver Driver) Build(
        SimClockMode mode, double multiplier = 1.0)
    {
        var wall = new FakeTimeProvider();
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(runId: 1, simTimeSeconds: 0, mode, multiplier);
        return (sim, wall, new SimClockDriver(sim, wall));
    }

    [Fact]
    public void Real_time_advances_one_sim_second_per_wall_second()
    {
        (SimTimeProvider sim, FakeTimeProvider wall, SimClockDriver driver) =
            Build(SimClockMode.RealTime);

        wall.Advance(TimeSpan.FromSeconds(30));
        driver.Tick().ShouldBe(30);

        wall.Advance(TimeSpan.FromSeconds(12));
        driver.Tick().ShouldBe(42);
        sim.GetUtcNow().ShouldBe(Epoch.AddSeconds(42));
    }

    [Fact]
    public void Scaled_advances_by_the_multiplier()
    {
        (_, FakeTimeProvider wall, SimClockDriver driver) =
            Build(SimClockMode.Scaled, multiplier: 60.0);

        // One wall second at 60x is one simulated minute.
        wall.Advance(TimeSpan.FromSeconds(1));
        driver.Tick().ShouldBe(60);

        wall.Advance(TimeSpan.FromSeconds(10));
        driver.Tick().ShouldBe(660);
    }

    [Fact]
    public void Scaled_below_one_carries_the_remainder_instead_of_dropping_it()
    {
        (_, FakeTimeProvider wall, SimClockDriver driver) =
            Build(SimClockMode.Scaled, multiplier: 0.25);

        // A quarter-speed clock gains 0.25 sim-seconds per wall second. Decision 0004 fixes the
        // step at 1 s, so the first three ticks must accumulate rather than round to zero.
        wall.Advance(TimeSpan.FromSeconds(1));
        driver.Tick().ShouldBe(0);
        wall.Advance(TimeSpan.FromSeconds(1));
        driver.Tick().ShouldBe(0);
        wall.Advance(TimeSpan.FromSeconds(1));
        driver.Tick().ShouldBe(0);
        wall.Advance(TimeSpan.FromSeconds(1));
        driver.Tick().ShouldBe(1);
    }

    [Fact]
    public void Paused_does_not_advance_however_much_wall_time_passes()
    {
        (SimTimeProvider sim, FakeTimeProvider wall, SimClockDriver driver) =
            Build(SimClockMode.Paused);

        wall.Advance(TimeSpan.FromHours(3));
        driver.Tick().ShouldBe(0);
        sim.SimTimeSeconds.ShouldBe(0);
    }

    [Fact]
    public void Single_step_ignores_wall_time_and_advances_only_on_step()
    {
        (_, FakeTimeProvider wall, SimClockDriver driver) =
            Build(SimClockMode.SingleStep);

        wall.Advance(TimeSpan.FromMinutes(5));
        driver.Tick().ShouldBe(0);

        driver.Step(1).ShouldBe(1);
        driver.Step(1).ShouldBe(2);
    }

    [Fact]
    public void As_fast_as_possible_ignores_wall_time_and_advances_on_step()
    {
        (_, FakeTimeProvider wall, SimClockDriver driver) =
            Build(SimClockMode.AsFastAsPossible);

        // The engine, not the wall clock, decides how far a batch got.
        wall.Advance(TimeSpan.FromMilliseconds(1));
        driver.Tick().ShouldBe(0);

        driver.Step(3_600).ShouldBe(3_600);
        driver.Step(3_600).ShouldBe(7_200);
    }

    [Fact]
    public void A_step_must_advance()
    {
        (_, _, SimClockDriver driver) = Build(SimClockMode.SingleStep);
        Should.Throw<ArgumentOutOfRangeException>(() => driver.Step(0));
        Should.Throw<ArgumentOutOfRangeException>(() => driver.Step(-1));
    }
}

/// <summary>
/// PLAN.md 0.5: "pause/resume and speed changes never make time go backwards."
/// </summary>
[Trait("Category", "Unit")]
public class SimClockMonotonicityTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Pause_and_resume_never_rewinds()
    {
        var wall = new FakeTimeProvider();
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 0, SimClockMode.RealTime);
        var driver = new SimClockDriver(sim, wall);

        wall.Advance(TimeSpan.FromSeconds(10));
        long atPause = driver.Tick();

        sim.Apply(1, sim.SimTimeSeconds, SimClockMode.Paused);
        wall.Advance(TimeSpan.FromHours(1));
        driver.Tick().ShouldBe(atPause);

        // Resuming must not apply the paused hour retroactively.
        sim.Apply(1, sim.SimTimeSeconds, SimClockMode.RealTime);
        driver.ResetWallBaseline();
        wall.Advance(TimeSpan.FromSeconds(5));
        driver.Tick().ShouldBe(atPause + 5);
    }

    [Fact]
    public void Speed_changes_never_rewind()
    {
        var wall = new FakeTimeProvider();
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 0, SimClockMode.Scaled, 60.0);
        var driver = new SimClockDriver(sim, wall);

        wall.Advance(TimeSpan.FromSeconds(2));
        long fast = driver.Tick();
        fast.ShouldBe(120);

        sim.Apply(1, sim.SimTimeSeconds, SimClockMode.Scaled, 0.5);
        wall.Advance(TimeSpan.FromSeconds(10));
        driver.Tick().ShouldBeGreaterThanOrEqualTo(fast);
    }

    [Fact]
    public void An_earlier_command_in_the_same_run_is_ignored_not_applied()
    {
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 1_000, SimClockMode.RealTime);

        // A late or duplicated broadcast. A subscriber must not rewind or throw.
        sim.Apply(1, 500, SimClockMode.Paused).ShouldBeFalse();

        sim.SimTimeSeconds.ShouldBe(1_000);
        sim.Mode.ShouldBe(SimClockMode.RealTime, "the whole stale command is discarded, not just its time");
        sim.IgnoredRewindCount.ShouldBe(1);
    }

    [Fact]
    public void A_new_run_resets_time_which_is_the_one_legitimate_rewind()
    {
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 5_000, SimClockMode.RealTime);

        sim.Apply(2, 0, SimClockMode.Paused).ShouldBeTrue();
        sim.SimTimeSeconds.ShouldBe(0);
        sim.RunId.ShouldBe(2u);
        sim.IgnoredRewindCount.ShouldBe(0, "a restart is not a rewind");
    }

    [Fact]
    public void A_command_from_an_older_run_is_ignored()
    {
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(2, 100, SimClockMode.RealTime);
        sim.Apply(1, 9_999, SimClockMode.RealTime).ShouldBeFalse();
        sim.SimTimeSeconds.ShouldBe(100);
        sim.RunId.ShouldBe(2u);
    }

    [Fact]
    public void Negative_sim_time_is_rejected()
    {
        var sim = new SimTimeProvider(Epoch);
        Should.Throw<ArgumentOutOfRangeException>(() => sim.Apply(1, -1, SimClockMode.RealTime));
    }

    [Fact]
    public void A_scaled_clock_rejects_an_unusable_multiplier()
    {
        var sim = new SimTimeProvider(Epoch);
        Should.Throw<ArgumentOutOfRangeException>(
            () => sim.Apply(1, 0, SimClockMode.Scaled, 0.0));
        Should.Throw<ArgumentOutOfRangeException>(
            () => sim.Apply(1, 0, SimClockMode.Scaled, double.NaN));
    }
}

/// <summary>
/// PLAN.md 0.5: "for any sequence of clock commands, sim time is monotonic."
/// </summary>
[Trait("Category", "Property")]
public class SimClockMonotonicityPropertyTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    // Every mode including Unspecified: a publisher sending an unset enum must not break
    // monotonicity either.
    private static readonly Gen<SimClockMode> Modes = Gen.Enum<SimClockMode>();

    /// <summary>A clock command: run id, sim time, mode, multiplier.</summary>
    private static readonly Gen<(uint, long, SimClockMode, double)> Commands =
        Gen.Select(Gen.UInt[1, 3], Gen.Long[0, 100_000], Modes, Gen.Double[0.1, 1_000.0]);

    [Fact]
    public void Sim_time_is_monotonic_within_a_run_for_any_command_sequence()
    {
        Commands.Array[1, 40].Sample(commands =>
        {
            var sim = new SimTimeProvider(Epoch);
            uint currentRun = 0;
            long previous = 0;

            foreach ((uint runId, long simTime, SimClockMode mode, double multiplier) in commands)
            {
                sim.Apply(runId, simTime, mode, multiplier);

                if (sim.RunId != currentRun)
                {
                    // A restart legitimately resets time; monotonicity is per run.
                    currentRun = sim.RunId;
                    previous = sim.SimTimeSeconds;
                    continue;
                }

                if (sim.SimTimeSeconds < previous)
                {
                    return false;
                }

                previous = sim.SimTimeSeconds;
            }

            return true;
        });
    }

    [Fact]
    public void GetUtcNow_never_moves_backwards_within_a_run()
    {
        Gen.Long[0, 100_000].Array[1, 40].Sample(times =>
        {
            var sim = new SimTimeProvider(Epoch);
            sim.Apply(1, 0, SimClockMode.RealTime);
            DateTimeOffset previous = sim.GetUtcNow();

            foreach (long t in times)
            {
                sim.Apply(1, t, SimClockMode.RealTime);
                DateTimeOffset now = sim.GetUtcNow();
                if (now < previous)
                {
                    return false;
                }

                previous = now;
            }

            return true;
        });
    }
}

/// <summary>
/// PLAN.md 0.5: "timers scheduled against SimTimeProvider fire at the correct sim time at any
/// speed."
/// </summary>
[Trait("Category", "Unit")]
public class SimTimerTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(SimClockMode.RealTime, 1.0)]
    [InlineData(SimClockMode.Scaled, 60.0)]
    [InlineData(SimClockMode.Scaled, 0.5)]
    [InlineData(SimClockMode.AsFastAsPossible, 1.0)]
    public void A_timer_fires_at_the_same_sim_time_at_any_speed(SimClockMode mode, double multiplier)
    {
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 0, mode, multiplier);

        var firedAt = new List<long>();
        using ITimer timer = sim.CreateTimer(
            _ => firedAt.Add(sim.SimTimeSeconds), null,
            TimeSpan.FromSeconds(300), Timeout.InfiniteTimeSpan);

        sim.AdvanceTo(299);
        firedAt.ShouldBeEmpty("not yet due");

        sim.AdvanceTo(300);
        firedAt.ShouldBe([300L], $"mode {mode} x{multiplier}");

        sim.AdvanceTo(900);
        firedAt.Count.ShouldBe(1, "a one-shot timer must not repeat");
    }

    [Fact]
    public void A_periodic_timer_fires_on_each_interval()
    {
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 0, SimClockMode.RealTime);

        var firedAt = new List<long>();
        using ITimer timer = sim.CreateTimer(
            _ => firedAt.Add(sim.SimTimeSeconds), null,
            TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(300));

        sim.AdvanceTo(300);
        sim.AdvanceTo(600);
        sim.AdvanceTo(900);

        firedAt.ShouldBe([300L, 600L, 900L]);
    }

    [Fact]
    public void A_large_jump_fires_a_periodic_timer_once_not_once_per_missed_period()
    {
        // At "as fast as possible" the clock can jump an hour at a time. Firing 12 times for a
        // 5-minute timer would be a callback storm; decision 0031 chooses one catch-up fire.
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 0, SimClockMode.AsFastAsPossible);

        int fires = 0;
        using ITimer timer = sim.CreateTimer(
            _ => fires++, null, TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(300));

        sim.AdvanceTo(3_600);
        fires.ShouldBe(1);

        sim.AdvanceTo(3_900);
        fires.ShouldBe(2, "and it stays on the 300 s grid afterwards");
    }

    [Fact]
    public void A_disposed_timer_does_not_fire()
    {
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 0, SimClockMode.RealTime);

        int fires = 0;
        ITimer timer = sim.CreateTimer(_ => fires++, null,
            TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
        timer.Dispose();

        sim.AdvanceTo(100);
        fires.ShouldBe(0);
    }

    [Fact]
    public void A_restart_cancels_pending_timers()
    {
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 0, SimClockMode.RealTime);

        int fires = 0;
        using ITimer timer = sim.CreateTimer(_ => fires++, null,
            TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);

        sim.Apply(2, 0, SimClockMode.RealTime);
        sim.AdvanceTo(100);

        fires.ShouldBe(0, "a timer scheduled against the previous run is meaningless");
    }

    [Fact]
    public void An_infinite_due_time_never_fires_until_changed()
    {
        var sim = new SimTimeProvider(Epoch);
        sim.Apply(1, 0, SimClockMode.RealTime);

        int fires = 0;
        using ITimer timer = sim.CreateTimer(_ => fires++, null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        sim.AdvanceTo(10_000);
        fires.ShouldBe(0);

        timer.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        sim.AdvanceTo(10_005);
        fires.ShouldBe(1);
    }
}
