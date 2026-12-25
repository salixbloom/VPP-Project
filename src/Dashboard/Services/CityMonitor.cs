using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using ServiceDefaults;

namespace Dashboard.Services;

/// <summary>
/// Reads the city-wide figures once for every viewer, and keeps the day's power history so it is
/// there when someone opens the page (decision 0081).
/// </summary>
internal sealed class CityMonitor(BackendClient backend) : BackgroundService
{
    internal const int MaxSamples = 1440;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    // A stopped service can hold a connection open instead of refusing it (decision 0078).
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(15);

    private readonly List<PowerSample> _history = [];
    private long _sampleSpacing;
    private static readonly Stage PollStage = StageTimings.Stage("refresh/read the services");
    private long _lastAdvance = Stopwatch.GetTimestamp();
    private int _earningsFor = -1;
    private volatile CityState _state = CityState.Empty;

    public CityState State => _state;
    internal IReadOnlyList<PowerSample> History => _history;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            long started = Stopwatch.GetTimestamp();
            using (PollStage.Measure())
            {
                await PollAsync(stoppingToken).ConfigureAwait(false);
            }


            // On a very large city a reading is slow to compute. Stay under a quarter of the time.
            TimeSpan rest = Stopwatch.GetElapsedTime(started) * 3;
            await Task.Delay(rest > Interval ? rest : Interval, stoppingToken).ConfigureAwait(false);
        }
    }

    internal async Task PollAsync(CancellationToken stoppingToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(Patience);
        Task<PowerMixDto?> mixTask = backend.GetPowerMixAsync(null, timeout.Token);
        Task<LiveEventFeedDto?> eventsTask = backend.GetEventsAsync(timeout.Token);
        Task<LiveForecastDto?> forecastTask = backend.GetForecastAsync(timeout.Token);
        Task<CapacitySettlementStatusDto?> settlementTask = backend.GetSettlementStatusAsync(timeout.Token);
        Task<SimControlStatusDto?> controlTask = backend.GetSimControlAsync(timeout.Token);
        PowerMixDto? mix = await mixTask.ConfigureAwait(false);
        LiveEventFeedDto? events = await eventsTask.ConfigureAwait(false);
        LiveForecastDto? forecast = await forecastTask.ConfigureAwait(false);
        CapacitySettlementStatusDto? settlement = await settlementTask.ConfigureAwait(false);
        SimControlStatusDto? control = await controlTask.ConfigureAwait(false);
        if (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        if (mix is not null)
        {
            Record(mix, control?.Sky?.AveragePercent);
        }

        List<string> silent = [];
        if (mix is null || events is null)
        {
            silent.Add("VPP service");
        }

        if (settlement is null)
        {
            silent.Add("market service");
        }

        // Circuit zero is the sum of every circuit.
        float? available = forecast?.Series.FirstOrDefault(series => series.CircuitId == 0)?.Points
            .Where(point => point.ActualKw.HasValue).MaxBy(point => point.SimTimeSeconds)?.ActualKw;
        _state = new CityState(mix ?? _state.Mix, events ?? _state.Events, available ?? _state.AvailableKw,
            await EarningsAsync(settlement, mix ?? _state.Mix, timeout.Token).ConfigureAwait(false),
            [.. _history], silent, Stopwatch.GetElapsedTime(_lastAdvance) > StallAfter);
    }

    /// <summary>The ledger grows with every event, so it is read only when another one has settled.</summary>
    private async Task<EarningsDto?> EarningsAsync(CapacitySettlementStatusDto? settlement, PowerMixDto? mix, CancellationToken ct)
    {
        if (settlement is null)
        {
            return _state.Earnings;
        }

        if (!settlement.Enabled)
        {
            return null;
        }

        if (settlement.SettledEvents == 0)
        {
            return new EarningsDto(0, 0, 0);
        }

        if (settlement.SettledEvents == _earningsFor)
        {
            return _state.Earnings;
        }

        IReadOnlyList<LedgerEntryDto> ledger = await backend.GetLedgerAsync(0, Math.Max(1, (mix?.SimTimeSeconds ?? 0) + 1), ct)
            .ConfigureAwait(false);
        if (ledger.Count == 0)
        {
            return _state.Earnings;
        }

        _earningsFor = settlement.SettledEvents;
        return new EarningsDto(ledger.Sum(entry => entry.TotalUsd), ledger.Sum(entry => entry.CustomerShareUsd), settlement.SettledEvents);
    }

    internal void Record(PowerMixDto mix, double? sunPercent = null)
    {
        long last = _history.Count > 0 ? _history[^1].SimTimeSeconds : -1;
        if (mix.SimTimeSeconds != (_state.Mix?.SimTimeSeconds ?? -1))
        {
            _lastAdvance = Stopwatch.GetTimestamp();
        }

        if (mix.SimTimeSeconds < last)
        {
            // The simulation was restarted.
            _history.Clear();
            _sampleSpacing = 0;
            _earningsFor = -1;
            last = -1;
        }

        // Before the first device reports there is nothing to plot.
        if (mix.Kinds.Sum(row => row.Reporting) == 0 || (last >= 0 && mix.SimTimeSeconds < last + Math.Max(1, _sampleSpacing)))
        {
            return;
        }

        _history.Add(PowerSample.From(mix, sunPercent));
        if (_history.Count > MaxSamples)
        {
            // Keep the whole run at half the detail rather than losing its start.
            for (int index = _history.Count - 2; index > 0; index -= 2)
            {
                _history.RemoveAt(index);
            }

            _sampleSpacing = (_history[^1].SimTimeSeconds - _history[0].SimTimeSeconds) / _history.Count;
        }
    }
}
