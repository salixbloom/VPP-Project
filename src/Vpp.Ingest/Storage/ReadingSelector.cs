using Contracts.V1;
using Vpp.Fleet;

namespace Vpp.Ingest.Storage;

/// <summary>Which readings are kept in the database. The live VPP always sees every one.</summary>
internal enum ReadingStorage
{
    /// <summary>Everything except base load that has only wobbled.</summary>
    Changes,

    /// <summary>Every reading received.</summary>
    All,

    /// <summary>Changes for one home in a hundred, plus everything during VPP calls and grid limits.</summary>
    LongRun,
}

/// <summary>
/// Chooses the readings worth storing (decision 0088). Used by one MQTT client, which delivers one
/// message at a time.
/// </summary>
internal sealed class ReadingSelector(ReadingStorage storage, DeviceRegistry registry, CircuitConstraintTracker constraints)
{
    internal const uint HomesPerSample = 100;
    internal const int LongestGapSeconds = 60;

    // Base load wobbles by up to 15% every second, so two readings of one steady load can be 35% apart.
    private const float SteadyShare = 0.36f;
    private const float SteadyKw = 0.10f;

    private readonly Dictionary<uint, (long Time, float PowerKw)> _baseLoads = [];

    internal static ReadingStorage Parse(string? value) => value switch
    {
        null or "" or "changes" => ReadingStorage.Changes,
        "all" => ReadingStorage.All,
        "long-run" => ReadingStorage.LongRun,
        _ => throw new InvalidOperationException($"TELEMETRY_STORAGE must be changes, all or long-run, not '{value}'."),
    };

    internal bool ShouldStore(DeviceReading reading, uint circuitId)
    {
        if (storage == ReadingStorage.All || reading.UnderDispatch || registry.Find(reading.DeviceId) is not { } device)
        {
            return true;
        }

        if (storage == ReadingStorage.LongRun)
        {
            if (constraints.IsConstrained(circuitId))
            {
                return true;
            }

            if (device.HomeId % HomesPerSample != 0)
            {
                return false;
            }
        }

        if (device.Kind != DeviceKind.BaseLoad)
        {
            return true;
        }

        // An earlier time means a new run or a late message. Store it and compare from there.
        if (_baseLoads.TryGetValue(reading.DeviceId, out (long Time, float PowerKw) last)
            && reading.SimTimeSeconds >= last.Time && reading.SimTimeSeconds < last.Time + LongestGapSeconds
            && Math.Abs(reading.PowerKw - last.PowerKw) <= Math.Max(SteadyKw, SteadyShare * last.PowerKw))
        {
            return false;
        }

        _baseLoads[reading.DeviceId] = (reading.SimTimeSeconds, reading.PowerKw);
        return true;
    }
}
