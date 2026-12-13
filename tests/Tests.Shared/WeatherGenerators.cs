using CsCheck;
using Sim.Core.Engine;

namespace Tests.Shared;

/// <summary>Fixed-clock weather inputs for property tests (PLAN.md 1.8).</summary>
public static class WeatherGenerators
{
    /// <summary>Aligned channel samples with irregular positive gaps and varied conditions.</summary>
    public static Gen<(long Seconds, WeatherSample Sample)[]> Trace =>
        Gen.Int[2, 12].SelectMany(length =>
            Gen.Select(Gen.Int[1, 3600], Gen.Int[-450, 550], Gen.Int[0, 12500]).Array[length].Select(values =>
            {
                (long Seconds, WeatherSample Sample)[] trace = new (long, WeatherSample)[values.Length];
                long seconds = -3600;
                for (int i = 0; i < values.Length; i++)
                {
                    (int gap, int temperature, int irradiance) = values[i];
                    seconds += gap;
                    trace[i] = (seconds, new WeatherSample(temperature / 10f, irradiance / 10f));
                }

                return trace;
            }));
}
