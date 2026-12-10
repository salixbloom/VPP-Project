using Contracts.V1;
using Shouldly;
using Sim.Core;
using Sim.Host;
using Xunit;

namespace Sim.Host.Tests;

/// <summary>
/// The adapter is how <c>PLAN.md</c> 0.5's "follows <c>ClockState</c> messages" is satisfied.
/// It lives here rather than in <c>Sim.Core</c> so the hot path keeps no protobuf dependency
/// (decision 0031).
/// </summary>
[Trait("Category", "Unit")]
public class ClockStateAdapterTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(ClockMode.RealTime, SimClockMode.RealTime)]
    [InlineData(ClockMode.Scaled, SimClockMode.Scaled)]
    [InlineData(ClockMode.AsFastAsPossible, SimClockMode.AsFastAsPossible)]
    [InlineData(ClockMode.Paused, SimClockMode.Paused)]
    [InlineData(ClockMode.SingleStep, SimClockMode.SingleStep)]
    [InlineData(ClockMode.Unspecified, SimClockMode.Unspecified)]
    public void Every_wire_mode_maps_to_its_core_mode(ClockMode wire, SimClockMode expected)
    {
        ClockStateAdapter.ToSimClockMode(wire).ShouldBe(expected);
    }

    [Fact]
    public void Every_wire_mode_is_covered_by_the_mapping()
    {
        // Guards the theory above: a mode added to the .proto without a mapping would otherwise
        // fall through to Unspecified unnoticed.
        foreach (ClockMode wire in Enum.GetValues<ClockMode>())
        {
            SimClockMode mapped = ClockStateAdapter.ToSimClockMode(wire);
            if (wire != ClockMode.Unspecified)
            {
                mapped.ShouldNotBe(
                    SimClockMode.Unspecified,
                    $"{wire} has no mapping in ClockStateAdapter");
            }
        }
    }

    [Fact]
    public void A_clock_state_message_is_applied()
    {
        var sim = new SimTimeProvider(Epoch);
        var state = new ClockState
        {
            RunId = 4,
            SimTimeSeconds = 1_800,
            Mode = ClockMode.Scaled,
            SpeedMultiplier = 60.0,
        };

        ClockStateAdapter.Apply(sim, state).ShouldBeTrue();

        sim.RunId.ShouldBe(4u);
        sim.SimTimeSeconds.ShouldBe(1_800);
        sim.Mode.ShouldBe(SimClockMode.Scaled);
        sim.SpeedMultiplier.ShouldBe(60.0);
        sim.GetUtcNow().ShouldBe(Epoch.AddSeconds(1_800));
    }

    [Fact]
    public void A_late_duplicate_message_is_ignored_rather_than_rewinding()
    {
        var sim = new SimTimeProvider(Epoch);
        ClockStateAdapter.Apply(sim, new ClockState
        {
            RunId = 1,
            SimTimeSeconds = 1_000,
            Mode = ClockMode.RealTime,
        });

        bool applied = ClockStateAdapter.Apply(sim, new ClockState
        {
            RunId = 1,
            SimTimeSeconds = 400,
            Mode = ClockMode.RealTime,
        });

        applied.ShouldBeFalse();
        sim.SimTimeSeconds.ShouldBe(1_000);
    }

    [Fact]
    public void A_scaled_message_with_a_rubbish_multiplier_falls_back_instead_of_throwing()
    {
        // A publisher sending 0 or NaN must not kill every subscriber. Decision 0031 chooses a
        // real-time fallback over an exception.
        var sim = new SimTimeProvider(Epoch);

        ClockStateAdapter.Apply(sim, new ClockState
        {
            RunId = 1,
            SimTimeSeconds = 10,
            Mode = ClockMode.Scaled,
            SpeedMultiplier = 0.0,
        }).ShouldBeTrue();

        sim.Mode.ShouldBe(SimClockMode.RealTime);
        sim.SpeedMultiplier.ShouldBe(1.0);

        ClockStateAdapter.Apply(sim, new ClockState
        {
            RunId = 1,
            SimTimeSeconds = 20,
            Mode = ClockMode.Scaled,
            SpeedMultiplier = double.NaN,
        }).ShouldBeTrue();

        sim.Mode.ShouldBe(SimClockMode.RealTime);
    }

    [Fact]
    public void A_negative_sim_time_is_rejected_without_throwing()
    {
        var sim = new SimTimeProvider(Epoch);
        ClockStateAdapter.Apply(sim, new ClockState
        {
            RunId = 1,
            SimTimeSeconds = -5,
            Mode = ClockMode.RealTime,
        }).ShouldBeFalse();

        sim.SimTimeSeconds.ShouldBe(0);
    }

    [Fact]
    public void Null_arguments_are_rejected()
    {
        var sim = new SimTimeProvider(Epoch);
        Should.Throw<ArgumentNullException>(() => ClockStateAdapter.Apply(sim, null!));
        Should.Throw<ArgumentNullException>(
            () => ClockStateAdapter.Apply(null!, new ClockState()));
    }
}
