using Vpp.Dispatch;
using Vpp.Fleet;
using Vpp.Forecast;
using Vpp.Pooling;
using Vpp.Rules;

namespace Vpp.Ingest;

internal sealed record AvailabilityPoint(long SimTimeSeconds, float? ActualKw, long? IssuedAtSeconds,
    float? P50Kw, float? P90Kw, int SampleCount);

internal sealed record AvailabilitySeries(uint CircuitId, IReadOnlyList<AvailabilityPoint> Points);

internal sealed record LiveForecastResponse(string Profile, long SimTimeSeconds, int SampleIntervalSeconds,
    int HorizonSeconds, int HistoryWindowSeconds, IReadOnlyList<AvailabilitySeries> Series);

internal readonly record struct ObservedCapacity(float AvailableKw, float RatedKw);

/// <summary>Records real pool observations and immutable five-minute-ahead forecasts on the sim clock.</summary>
internal sealed class LiveForecast(DeviceRegistry registry, FleetState fleet, EventHistory history,
    PoolingEngine pooling, RulesProfile profile, MarketCandidates? candidates = null)
{
    internal const int SampleSeconds = 60;
    internal const int HorizonSeconds = 300;
    internal const int LookbackSeconds = 900;
    private const int MinimumSamples = 3;
    private const int DisplaySeconds = 3600;
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, SortedDictionary<long, AvailabilityPoint>> _series = [];
    private long _lastSample;

    public void OnClockAdvanced(long now)
    {
        if (now < _lastSample + SampleSeconds || registry.RunId is null)
        {
            return;
        }

        RegistrySnapshot roster = registry.Snapshot();
        Dictionary<uint, ObservedCapacity> observations = roster.Homes.Values
            .Select(home => home.CircuitId).Distinct().ToDictionary(id => id, _ => default(ObservedCapacity));
        if (!profile.WholesaleMarketAccess && candidates is not null)
        {
            foreach (MarketCircuitCandidate candidate in candidates.Read(HorizonSeconds, includeMeteredLoad: false).Circuits)
            {
                observations[candidate.CircuitId] = new(candidate.AvailableKw, candidate.RatedKw);
            }
        }
        else
        {
            foreach (Pool pool in pooling.BuildPools(now, profile).Where(pool => pool.IsPoolable))
            {
                float available = 0;
                float rated = 0;
                foreach (uint id in pool.DeviceIds)
                {
                    if (roster.Devices.GetValueOrDefault(id) is not { } device
                        || fleet.Snapshot(id, now) is not { } snapshot || snapshot.LastSimTimeSeconds > now)
                    {
                        continue;
                    }

                    float kw = Dispatcher.AvailableDischargeKw(device, snapshot, HorizonSeconds);
                    if (EnrollmentValidator.Validate(device, snapshot, history, -kw, now, HorizonSeconds) == DenialReason.None)
                    {
                        available += kw;
                        rated += device.MaxDischargeKw;
                    }
                }

                observations[pool.CircuitId] = new(available, rated);
            }
        }

        // Circuit IDs start at one. Zero denotes the sum of the currently poolable circuits.
        observations[0] = new(observations.Values.Sum(value => value.AvailableKw),
            observations.Values.Sum(value => value.RatedKw));
        Observe(now, observations);
    }

    internal void Observe(long now, IReadOnlyDictionary<uint, ObservedCapacity> observations)
    {
        lock (_gate)
        {
            if (now < _lastSample + SampleSeconds)
            {
                return;
            }

            _lastSample = now;
            foreach ((uint circuitId, ObservedCapacity observation) in observations)
            {
                if (!_series.TryGetValue(circuitId, out SortedDictionary<long, AvailabilityPoint>? points))
                {
                    points = [];
                    _series.Add(circuitId, points);
                }

                AvailabilityPoint point = points.GetValueOrDefault(now) ?? new(now, null, null, null, null, 0);
                points[now] = point with { ActualKw = observation.AvailableKw };

                float[] recent = [.. points.Values.Where(p => p.SimTimeSeconds >= now - LookbackSeconds
                    && p.SimTimeSeconds <= now && p.ActualKw.HasValue).Select(p => p.ActualKw!.Value)];
                if (recent.Length >= MinimumSamples)
                {
                    AvailabilityForecastResult prediction = AvailabilityForecaster.ForecastRecent(recent, observation.RatedKw);
                    long target = now + HorizonSeconds;
                    points[target] = new(target, null, now, prediction.P50Kw, prediction.P90Kw, recent.Length);
                }

                foreach (long old in points.Keys.TakeWhile(time => time < now - DisplaySeconds).ToArray())
                {
                    points.Remove(old);
                }
            }
        }
    }

    internal LiveForecastResponse Snapshot()
    {
        lock (_gate)
        {
            return new(profile.Name, _lastSample, SampleSeconds, HorizonSeconds, LookbackSeconds,
                [.. _series.OrderBy(pair => pair.Key).Select(pair =>
                    new AvailabilitySeries(pair.Key, [.. pair.Value.Values]))]);
        }
    }
}
