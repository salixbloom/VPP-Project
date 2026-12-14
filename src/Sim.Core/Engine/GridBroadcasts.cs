namespace Sim.Core.Engine;

/// <summary>Grid inputs applied from the given simulation second until replaced by another broadcast.</summary>
/// <param name="SimTimeSeconds">First affected one-second interval.</param>
/// <param name="BatteryTargetKw">Signed setpoint per enrolled battery. Null returns to self-consumption.</param>
/// <param name="FrequencyDeviation">Dimensionless deviation from nominal grid frequency.</param>
public readonly record struct GridBroadcast(long SimTimeSeconds, float? BatteryTargetKw, float FrequencyDeviation);

/// <summary>Immutable dispatch and frequency broadcasts shared by both simulation engines.</summary>
public sealed class GridBroadcasts
{
    private readonly GridBroadcast[] _events;

    /// <summary>Copies the sorted broadcast timeline. The configured gain controls enrolled battery response in kW.</summary>
    public GridBroadcasts(IEnumerable<GridBroadcast> events, float frequencyGainKw)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (!float.IsFinite(frequencyGainKw) || frequencyGainKw < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(frequencyGainKw));
        }

        _events = events.ToArray();
        for (int index = 0; index < _events.Length; index++)
        {
            GridBroadcast signal = _events[index];
            if (signal.SimTimeSeconds < 0 || (index > 0 && signal.SimTimeSeconds <= _events[index - 1].SimTimeSeconds)
                || (signal.BatteryTargetKw is float target && !float.IsFinite(target))
                || !float.IsFinite(signal.FrequencyDeviation) || Math.Abs(signal.FrequencyDeviation) > 1f)
            {
                throw new ArgumentException("Broadcasts require increasing nonnegative times, finite targets and per-unit frequency deviations in [-1, 1].", nameof(events));
            }
        }

        FrequencyGainKw = frequencyGainKw;
    }

    /// <summary>Positive gain increases draw above nominal frequency and reduces it below nominal.</summary>
    public float FrequencyGainKw { get; }

    internal GridBroadcast At(long now)
    {
        int next = UpperBound(now);
        return next == 0 ? default : _events[next - 1];
    }

    internal long NextAfter(long now)
    {
        int next = UpperBound(now);
        return next == _events.Length ? long.MaxValue : _events[next].SimTimeSeconds;
    }

    private int UpperBound(long now)
    {
        int low = 0;
        int high = _events.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_events[middle].SimTimeSeconds <= now)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }
}
