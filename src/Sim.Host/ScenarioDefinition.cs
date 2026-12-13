using System.Security.Cryptography;
using Contracts.V1;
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
    string? CheckpointPath,
    string? RestorePath)
{
    internal int ScheduleOffsetSeconds => File.UtcOffsetSeconds + (int)Epoch.TimeOfDay.TotalSeconds;
    internal TimeSpan TickInterval => File.Speed == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(1 / File.Speed);

    internal IWeatherSource BuildWeather() => Overrides.Length == 0
        ? BaselineWeather
        : new WeatherTimeline(BaselineWeather, Overrides);

    internal ClockState ClockAt(long time) => new()
    {
        RunId = File.RunId,
        SimTimeSeconds = time,
        Mode = File.Speed switch
        {
            0 => ClockMode.AsFastAsPossible,
            1 => ClockMode.RealTime,
            _ => ClockMode.Scaled,
        },
        SpeedMultiplier = File.Speed,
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
    });

    internal byte[] EventHistory(long time) => Hash(writer =>
    {
        int commands = Array.FindIndex(Dispatch, command => command.StartTimeSeconds >= time);
        if (commands < 0)
        {
            commands = Dispatch.Length;
        }

        writer.Write(commands);
        for (int index = 0; index < commands; index++)
        {
            DeviceCheckpoint.Write(writer, Dispatch[index]);
        }

        int overrides = Array.FindIndex(Overrides, item => item.AtSeconds >= time);
        if (overrides < 0)
        {
            overrides = Overrides.Length;
        }

        writer.Write(overrides);
        for (int index = 0; index < overrides; index++)
        {
            writer.Write(Overrides[index].AtSeconds);
            writer.Write((int)Overrides[index].Kind);
        }
    });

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
