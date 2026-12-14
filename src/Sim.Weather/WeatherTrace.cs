using Sim.Core.Engine;

namespace Sim.Weather;

/// <summary>A source value at one simulated second.</summary>
/// <param name="SimTimeSeconds">The second since the scenario's fixed epoch.</param>
/// <param name="Value">The value in the source channel's units.</param>
public readonly record struct WeatherObservation(long SimTimeSeconds, float Value);

/// <summary>Two independently timed weather channels, sampled by linear interpolation.</summary>
public sealed class WeatherTrace : IEventWeatherSource
{
    private readonly WeatherObservation[] _temperature;
    private readonly WeatherObservation[] _irradiance;

    /// <summary>Copies the channels in source order. Each channel must have strictly increasing samples.</summary>
    /// <param name="temperature">Outdoor temperatures in degrees Celsius.</param>
    /// <param name="irradiance">Nonnegative irradiance in W/m².</param>
    public WeatherTrace(IEnumerable<WeatherObservation> temperature, IEnumerable<WeatherObservation> irradiance)
    {
        ArgumentNullException.ThrowIfNull(temperature);
        ArgumentNullException.ThrowIfNull(irradiance);
        _temperature = temperature.ToArray();
        _irradiance = irradiance.ToArray();
        Validate(_temperature, nameof(temperature), requireNonnegative: false);
        Validate(_irradiance, nameof(irradiance), requireNonnegative: true);

        StartSeconds = Math.Max(_temperature[0].SimTimeSeconds, _irradiance[0].SimTimeSeconds);
        EndSeconds = Math.Min(_temperature[^1].SimTimeSeconds, _irradiance[^1].SimTimeSeconds);
        if (EndSeconds < StartSeconds)
        {
            throw new ArgumentException("The temperature and irradiance channels have no common time range.");
        }
    }

    /// <summary>The first simulated second with both channels available.</summary>
    public long StartSeconds { get; }

    /// <summary>The last simulated second with both channels available, inclusive.</summary>
    public long EndSeconds { get; }

    /// <inheritdoc />
    public WeatherSample Sample(long simTimeSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(simTimeSeconds, StartSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(simTimeSeconds, EndSeconds);
        return new WeatherSample(Interpolate(_temperature, simTimeSeconds), Interpolate(_irradiance, simTimeSeconds));
    }

    /// <inheritdoc />
    public long NextChangeAfter(long simTimeSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(simTimeSeconds, StartSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(simTimeSeconds, EndSeconds);
        long endOfCoverage = EndSeconds == long.MaxValue ? long.MaxValue : EndSeconds + 1;
        return Math.Min(endOfCoverage, Math.Min(
            FirstPossibleChange(_temperature, simTimeSeconds), FirstPossibleChange(_irradiance, simTimeSeconds)));
    }

    private static long FirstPossibleChange(ReadOnlySpan<WeatherObservation> values, long time)
    {
        int lower = 0;
        int upper = values.Length;
        while (lower < upper)
        {
            int middle = lower + ((upper - lower) / 2);
            if (values[middle].SimTimeSeconds <= time)
            {
                lower = middle + 1;
            }
            else
            {
                upper = middle;
            }
        }

        for (int right = lower; right < values.Length; right++)
        {
            WeatherObservation left = values[right - 1];
            float next = values[right].Value;
            // Even equal negative zeros can interpolate to positive zero between observations.
            if (left.Value != next || BitConverter.SingleToInt32Bits(left.Value) == int.MinValue
                || BitConverter.SingleToInt32Bits(next) == int.MinValue)
            {
                return Math.Max(time, left.SimTimeSeconds) + 1;
            }
        }

        return long.MaxValue;
    }

    /// <summary>Writes the epoch-relative observations used to identify a scenario's weather input.</summary>
    public void WriteIdentity(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        WriteChannel(writer, _temperature);
        WriteChannel(writer, _irradiance);
    }

    private static void WriteChannel(BinaryWriter writer, ReadOnlySpan<WeatherObservation> observations)
    {
        writer.Write(observations.Length);
        foreach (WeatherObservation observation in observations)
        {
            writer.Write(observation.SimTimeSeconds);
            writer.Write(observation.Value);
        }
    }

    private static void Validate(WeatherObservation[] observations, string parameter, bool requireNonnegative)
    {
        if (observations.Length == 0)
        {
            throw new ArgumentException("A weather channel needs at least one observation.", parameter);
        }

        for (int i = 0; i < observations.Length; i++)
        {
            WeatherObservation observation = observations[i];
            if (!float.IsFinite(observation.Value) || (requireNonnegative && observation.Value < 0))
            {
                throw new ArgumentException($"Weather observation {i + 1} has an invalid value.", parameter);
            }

            if (i > 0 && observation.SimTimeSeconds <= observations[i - 1].SimTimeSeconds)
            {
                throw new ArgumentException("Weather observation times must be strictly increasing.", parameter);
            }
        }
    }

    private static float Interpolate(WeatherObservation[] values, long time)
    {
        int lower = 0;
        int upper = values.Length - 1;
        while (lower <= upper)
        {
            int middle = lower + ((upper - lower) / 2);
            long timestamp = values[middle].SimTimeSeconds;
            if (timestamp == time)
            {
                return values[middle].Value;
            }

            if (timestamp < time)
            {
                lower = middle + 1;
            }
            else
            {
                upper = middle - 1;
            }
        }

        WeatherObservation left = values[upper];
        WeatherObservation right = values[lower];
        // Subtract before taking the double ratio, including across the signed long boundary.
        double fraction = unchecked((ulong)(time - left.SimTimeSeconds))
            / (double)unchecked((ulong)(right.SimTimeSeconds - left.SimTimeSeconds));
        return (float)(left.Value + (((double)right.Value - left.Value) * fraction));
    }
}
