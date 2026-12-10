using Contracts.V1;
using Sim.Core;

namespace Sim.Host;

/// <summary>
/// Maps the wire <see cref="ClockState"/> onto a <see cref="SimTimeProvider"/>, which is how
/// PLAN.md 0.5's "follows ClockState messages" is satisfied without putting the protobuf
/// dependency in Sim.Core. See docs/decisions/0031-sim-time-provider.md.
/// </summary>
internal static class ClockStateAdapter
{
    /// <summary>Translates the wire enum to the core one. Unknown values map to Unspecified.</summary>
    internal static SimClockMode ToSimClockMode(ClockMode mode) => mode switch
    {
        ClockMode.RealTime => SimClockMode.RealTime,
        ClockMode.Scaled => SimClockMode.Scaled,
        ClockMode.AsFastAsPossible => SimClockMode.AsFastAsPossible,
        ClockMode.Paused => SimClockMode.Paused,
        ClockMode.SingleStep => SimClockMode.SingleStep,
        _ => SimClockMode.Unspecified,
    };

    /// <summary>
    /// Applies a received ClockState. Returns false when the message was ignored as a rewind
    /// within the same run - late and duplicate deliveries are expected on MQTT, not errors.
    /// </summary>
    internal static bool Apply(SimTimeProvider provider, ClockState state)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(state);

        SimClockMode mode = ToSimClockMode(state.Mode);

        // A scaled clock with a nonsensical multiplier would throw inside Apply. A subscriber must
        // not die because a publisher sent rubbish, so fall back to real time and keep going.
        double multiplier = state.SpeedMultiplier;
        if (mode == SimClockMode.Scaled && (!double.IsFinite(multiplier) || multiplier <= 0.0))
        {
            mode = SimClockMode.RealTime;
            multiplier = 1.0;
        }

        if (state.SimTimeSeconds < 0)
        {
            return false;
        }

        return provider.Apply(state.RunId, state.SimTimeSeconds, mode, multiplier);
    }
}
