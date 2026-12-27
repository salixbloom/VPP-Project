using System.Security.Cryptography;
using Contracts.V1;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Grid;
using Sim.Weather;

namespace Sim.Host;

internal sealed record ScenarioDefinition(
    ScenarioFile File,
    City City,
    GridRatings? Ratings,
    IWeatherSource BaselineWeather,
    DateTimeOffset Epoch,
    DeviceCommand[] Dispatch,
    WeatherOverride[] Overrides,
    GridBroadcast[] Broadcasts,
    string? CheckpointPath,
    string? RestorePath,
    HomePlacement? Placement = null)
{
    /// <summary>Whether homes use generated thermostats, rather than a saved or surveyed city's.</summary>
    internal bool IsGeneratedCity => File.CityPath is null && File.SpokaneCity is null;

    internal int ScheduleOffsetSeconds => File.UtcOffsetSeconds + (int)Epoch.TimeOfDay.TotalSeconds;
    internal DateTime LocalStart => Epoch.UtcDateTime.AddSeconds(File.UtcOffsetSeconds);
    internal TimeSpan TickInterval => File.Speed == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(1 / File.Speed);

    internal IWeatherSource BuildWeather() => Overrides.Length == 0
        ? BaselineWeather
        : new WeatherTimeline(BaselineWeather, Overrides);

    /// <summary>The clouds, or null with historical weather, whose measured sunlight already includes them.</summary>
    internal Sky? BuildSky() => BaselineWeather is WeatherTrace ? null : CitySky.Over(City, File.Seed, File.Weather.Sky, Placement);

    internal GridBroadcasts? BuildGridBroadcasts() =>
        Broadcasts.Length == 0 ? null : new GridBroadcasts(Broadcasts, File.FrequencyGainKw);

    internal ClockState ClockAt(long time) => CreateClock(File.RunId, time, File.Speed);

    internal static ClockState CreateClock(uint runId, long time, double speed) => new()
    {
        RunId = runId,
        SimTimeSeconds = time,
        Mode = speed switch
        {
            0 => ClockMode.AsFastAsPossible,
            1 => ClockMode.RealTime,
            _ => ClockMode.Scaled,
        },
        SpeedMultiplier = speed,
    };

    internal byte[] WorldIdentity() => Hash(writer =>
    {
        writer.Write(File.Seed);
        writer.Write(Epoch.ToUnixTimeSeconds());
        writer.Write(File.UtcOffsetSeconds);
        CityFile.Write(writer.BaseStream, City);
        writer.Write(Ratings is not null);
        if (Ratings is { } ratings)
        {
            CheckpointColumns.Write(writer, ratings.Transformers);
            CheckpointColumns.Write(writer, ratings.Circuits);
            CheckpointColumns.Write(writer, ratings.Substations);
        }

        if (BaselineWeather is WeatherTrace trace)
        {
            writer.Write(true);
            trace.WriteIdentity(writer);
        }
        else
        {
            writer.Write(false);
            WeatherSample sample = BaselineWeather.Sample(0);
            writer.Write(sample.OutdoorC);
            writer.Write(sample.IrradianceWPerM2);
        }

        if (BaselineWeather is DailyWeather { Input: var daily })
        {
            writer.Write("dailyWeather");
            writer.Write(daily.LowC ?? 0f);
            writer.Write(daily.HighC ?? 0f);
            writer.Write(daily.PeakIrradianceWPerM2);
            writer.Write(daily.SunriseHour);
            writer.Write(daily.SunsetHour);
            foreach (DailyTemperatureInput point in daily.Temperatures)
            {
                writer.Write(point.Hour);
                writer.Write(point.OutdoorC);
            }
        }

        if (File.SolarPanelsHeat)
        {
            writer.Write("solarPanelsHeat");
        }

        if (File.PowerCuts)
        {
            writer.Write("powerCuts");
        }

        // Scenarios with no gain keep their existing checkpoint identity.
        if (File.FrequencyGainKw != 0f)
        {
            writer.Write(File.FrequencyGainKw);
        }

        // Preserve existing identities for scenarios with the original empty battery state.
        if (File.InitialBatterySocFraction != 0f)
        {
            writer.Write("initialBatterySocFraction");
            writer.Write(File.InitialBatterySocFraction);
        }

        // Cloud shadows depend on where homes are, which the city itself does not record.
        if (Placement is { } placement)
        {
            writer.Write("placement");
            CheckpointColumns.Write(writer, placement.X);
            CheckpointColumns.Write(writer, placement.Y);
        }
    });

    internal byte[] EventHistory(long time) => Hash(writer =>
    {
        int commands = CountBefore(Dispatch, command => command.StartTimeSeconds >= time);

        writer.Write(commands);
        for (int index = 0; index < commands; index++)
        {
            DeviceCheckpoint.Write(writer, Dispatch[index]);
        }

        int overrides = CountBefore(Overrides, item => item.AtSeconds >= time);

        writer.Write(overrides);
        for (int index = 0; index < overrides; index++)
        {
            writer.Write(Overrides[index].AtSeconds);
            writer.Write((int)Overrides[index].Kind);
        }

        int broadcasts = CountBefore(Broadcasts, item => item.SimTimeSeconds >= time);

        // Only the events applied before this completed boundary constrain a branch.
        if (broadcasts > 0)
        {
            writer.Write(broadcasts);
            for (int index = 0; index < broadcasts; index++)
            {
                GridBroadcast input = Broadcasts[index];
                writer.Write(input.SimTimeSeconds);
                writer.Write(input.BatteryTargetKw.HasValue);
                if (input.BatteryTargetKw is float target)
                {
                    writer.Write(target);
                }

                writer.Write(input.FrequencyDeviation);
            }
        }

        SkyChange[] skies = [.. File.Weather.Sky.Where(change => change.AtSeconds < time).OrderBy(change => change.AtSeconds)];
        if (skies.Length > 0)
        {
            writer.Write("sky");
            writer.Write(skies.Length);
            foreach (SkyChange change in skies)
            {
                writer.Write(change.AtSeconds);
                writer.Write((int)change.Kind);
            }
        }
    });

    /// <summary>How many items come before the first that <paramref name="atOrAfter"/> matches: all of them if none does.</summary>
    internal static int CountBefore<T>(T[] ordered, Predicate<T> atOrAfter)
    {
        int index = Array.FindIndex(ordered, atOrAfter);
        return index < 0 ? ordered.Length : index;
    }

    private static byte[] Hash(Action<BinaryWriter> write)
    {
        using SHA256 hash = SHA256.Create();
        using CryptoStream digest = new(Stream.Null, hash, CryptoStreamMode.Write);
        using BinaryWriter writer = new(digest);
        write(writer);
        writer.Flush();
        digest.FlushFinalBlock();
        return hash.Hash!;
    }

    private sealed class WeatherTimeline(IWeatherSource baseline, WeatherOverride[] config) : IWeatherSource
    {
        private readonly WeatherExtreme[] _events = config.Select(item =>
            new WeatherExtreme(baseline, item.Kind, item.AtSeconds)).ToArray();

        public WeatherSample Sample(long simTimeSeconds)
        {
            WeatherSample weather = baseline.Sample(simTimeSeconds);
            foreach (WeatherExtreme item in _events)
            {
                if (item.StartSeconds > simTimeSeconds)
                {
                    break;
                }

                weather = item.Apply(weather, simTimeSeconds);
            }

            return weather;
        }
    }
}
