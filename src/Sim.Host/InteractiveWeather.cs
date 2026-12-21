using Sim.Core.Engine;

namespace Sim.Host;

/// <summary>One operator-requested, one-hour temperature perturbation on the simulated clock.</summary>
internal sealed class InteractiveWeather(IWeatherSource baseline) : IWeatherSource
{
    internal const long HeatSpikeDurationSeconds = 3600;
    internal const float HeatSpikeDeltaC = 8;

    internal long StartSeconds { get; private set; } = -1;
    internal long EndSeconds { get; private set; } = -1;

    internal void Inject(long now)
    {
        StartSeconds = now;
        EndSeconds = checked(now + HeatSpikeDurationSeconds);
    }

    internal void Restore(long start, long end)
    {
        if ((start != -1 || end != -1) && (start < 0 || end < start || end - start != HeatSpikeDurationSeconds))
        {
            throw new InvalidDataException("Invalid interactive weather event in checkpoint.");
        }

        StartSeconds = start;
        EndSeconds = end;
    }

    public WeatherSample Sample(long simTimeSeconds)
    {
        WeatherSample weather = baseline.Sample(simTimeSeconds);
        return simTimeSeconds >= StartSeconds && simTimeSeconds < EndSeconds
            ? weather with { OutdoorC = weather.OutdoorC + HeatSpikeDeltaC }
            : weather;
    }
}
