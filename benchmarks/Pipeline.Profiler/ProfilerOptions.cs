using System.Globalization;

namespace Pipeline.Profiler;

internal sealed record ProfilerOptions(string ScenarioPath, int? Homes, double Speed, int WarmupSeconds, int Seconds, string? OutputPath, string Storage = "changes")
{
    internal const string Usage = """
        Options:
          --homes N         city size (default: the scenario's)
          --scenario PATH   a scenario with a syntheticCity (default: scenarios/medium-city-75k.json)
          --speed N         simulated seconds per second; 0 is as fast as possible (default 0)
          --warmup N        seconds before measuring (default 30)
          --seconds N       seconds to measure (default 60)
          --storage MODE    readings kept: changes, all or long-run (default changes)
          --out PATH        also save the numbers as JSON
        """;

    internal static ProfilerOptions? Parse(string[] args)
    {
        ProfilerOptions options = new(Path.Combine("scenarios", "medium-city-75k.json"), null, 0, 30, 60, null);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length)
            {
                return null;
            }

            string value = args[i + 1];
            bool whole = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number);
            ProfilerOptions? next = args[i] switch
            {
                "--homes" when whole && number >= 2 => options with { Homes = number },
                "--scenario" => options with { ScenarioPath = value },
                "--speed" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double speed)
                    && speed >= 0 && double.IsFinite(speed) => options with { Speed = speed },
                "--warmup" when whole => options with { WarmupSeconds = number },
                "--seconds" when whole && number > 0 => options with { Seconds = number },
                "--storage" when value is "changes" or "all" or "long-run" => options with { Storage = value },
                "--out" => options with { OutputPath = value },
                _ => null,
            };
            if (next is null)
            {
                return null;
            }

            options = next;
        }

        return options;
    }
}
