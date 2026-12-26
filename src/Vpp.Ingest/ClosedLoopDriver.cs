using Microsoft.Extensions.Logging;
using Vpp.Pooling;
using Vpp.Rules;

namespace Vpp.Ingest;

/// <summary>One scheduled dispatch attempt and what actually happened - decision 0060.</summary>
internal sealed record ClosedLoopFiring(DispatchScheduleEntry Entry, PoolDispatchAttempt Attempt);

/// <summary>
/// Closes the loop: hooked to <see cref="ClockTracker.Advanced"/>, fires every
/// <see cref="DispatchScheduleEntry"/> as sim time reaches it, through the same
/// <see cref="DispatchPublisherService.DispatchToPoolAsync"/> <c>POST /dispatch/pool/{circuitId}</c>
/// uses - <c>PLAN-phase2.md</c> 2.8, decision 0060.
/// <para>
/// Event-driven rather than polled on a timer: a comms outage that stops <c>sim/clock</c> from
/// arriving for a while does not need special handling here, because the very next clock
/// broadcast - whatever it reports - makes every entry scheduled during the gap due at once, in
/// order, exactly as if nothing had been missed.
/// </para>
/// </summary>
internal sealed partial class ClosedLoopDriver
{
    private readonly ILogger<ClosedLoopDriver> _logger;
    private readonly List<DispatchScheduleEntry> _entries;
    private readonly HashSet<DispatchScheduleEntry> _started = [];
    private readonly DispatchPublisherService _dispatch;
    private readonly PoolingEngine _poolingEngine;
    private readonly RulesProfile _profile;
    private readonly Lock _gate = new();
    private readonly List<ClosedLoopFiring> _history = [];
    private readonly MarketCandidates? _candidates;

    public ClosedLoopDriver(
        ILogger<ClosedLoopDriver> logger,
        DispatchSchedule schedule,
        DispatchPublisherService dispatch,
        PoolingEngine poolingEngine,
        RulesProfile profile, MarketCandidates? candidates = null)
    {
        _logger = logger;
        _entries = [.. schedule.Entries];
        _dispatch = dispatch;
        _poolingEngine = poolingEngine;
        _profile = profile;
        _candidates = candidates;
    }

    /// <summary>Every entry fired so far, in order.</summary>
    public IReadOnlyList<DispatchScheduleEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    internal bool TrySchedule(DispatchScheduleEntry entry, long now)
    {
        lock (_gate)
        {
            if (_entries.Contains(entry))
            {
                return true;
            }

            if (entry.CircuitId == 0 || !float.IsFinite(entry.TargetKw) || entry.TargetKw <= 0
                || entry.TriggerSimTimeSeconds <= now || !EventDelivery.IsMeterAligned(entry)
                || entry.Market is not { } terms || terms.BidId == 0 || !float.IsFinite(terms.ForecastKw)
                || terms.ForecastKw < entry.TargetKw
                || (terms.Product is "DayAheadEnergy" or "Reserves"
                    && (entry.DurationSeconds != 3600 || entry.TriggerSimTimeSeconds % 3600 != 0))
                || (terms.Product != "DayAheadEnergy" && terms.ClearingPriceUsd < 0)
                || (_profile.WholesaleMarketAccess
                    ? terms.Product is not ("Capacity" or "DayAheadEnergy" or "Reserves")
                    : terms.Product != "UtilityEvent")
                || _entries.Any(existing => existing.CircuitId == entry.CircuitId
                    && existing.TriggerSimTimeSeconds < entry.TriggerSimTimeSeconds + entry.DurationSeconds
                    && existing.TriggerSimTimeSeconds + existing.DurationSeconds > entry.TriggerSimTimeSeconds))
            {
                return false;
            }

            _entries.Add(entry);
            _entries.Sort((left, right) => left.TriggerSimTimeSeconds.CompareTo(right.TriggerSimTimeSeconds));
            return true;
        }
    }

    /// <summary>Lists a call that <see cref="GridReliefService"/> makes itself.</summary>
    internal void AddEmergency(DispatchScheduleEntry entry)
    {
        lock (_gate)
        {
            _started.Add(entry);
            _entries.Add(entry);
        }
    }

    internal void RecordEmergency(ClosedLoopFiring firing)
    {
        lock (_gate)
        {
            _history.Add(firing);
        }
    }

    public IReadOnlyList<ClosedLoopFiring> History
    {
        get
        {
            lock (_gate)
            {
                return [.. _history];
            }
        }
    }

    /// <summary>
    /// Hooked to <see cref="ClockTracker.Advanced"/>. Fires every newly-due entry exactly once -
    /// never re-evaluates one already fired, even if its pool's own state changes afterward.
    /// </summary>
    public void OnClockAdvanced(long simTimeSeconds)
    {
        IReadOnlyList<DispatchScheduleEntry> due;
        lock (_gate)
        {
            due = [.. _entries.Where(entry => entry.TriggerSimTimeSeconds <= simTimeSeconds && _started.Add(entry))];
        }

        foreach (DispatchScheduleEntry entry in due)
        {
            _ = FireAsync(entry, simTimeSeconds);
        }
    }

    /// <summary>
    /// Fire-and-forget from <see cref="OnClockAdvanced"/>, a synchronous event raised on the MQTT
    /// client's own callback thread - awaiting here would block the clock subscription itself.
    /// Any exception must therefore be caught and logged here: an unobserved one on a detached
    /// task would otherwise vanish rather than surface anywhere.
    /// </summary>
    private async Task FireAsync(DispatchScheduleEntry entry, long nowSimTimeSeconds)
    {
        try
        {
            PoolDispatchAttempt attempt;
            if (entry.Market is { Product: "UtilityEvent" or "DayAheadEnergy" } terms && _candidates is not null)
            {
                MarketCircuitCandidate? candidate = _candidates.Read(entry.DurationSeconds, terms.Product == "DayAheadEnergy",
                    includeMeteredLoad: false).Circuits
                    .FirstOrDefault(circuit => circuit.CircuitId == entry.CircuitId);
                attempt = candidate is { AvailableKw: > 0 }
                    ? new PoolDispatchAttempt(true, null, await _dispatch.DispatchTargetAsync(candidate.DeviceIds,
                        entry.TargetKw, entry.TriggerSimTimeSeconds, entry.DurationSeconds, CancellationToken.None).ConfigureAwait(false))
                    : new PoolDispatchAttempt(false, "NoEligibleMarketDevices", null);
            }
            else
            {
                attempt = await _dispatch.DispatchToPoolAsync(
                    entry.CircuitId, entry.TargetKw, entry.TriggerSimTimeSeconds, entry.DurationSeconds,
                    _poolingEngine, _profile, nowSimTimeSeconds, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            lock (_gate)
            {
                _history.Add(new ClosedLoopFiring(entry, attempt));
            }

            LogFired(entry.CircuitId, entry.TargetKw, attempt.Attempted,
                attempt.Result?.AchievedKw ?? 0f, attempt.RefusalReason);
        }
#pragma warning disable CA1031 // Fire-and-forget from a sync event: this is the only backstop.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            lock (_gate)
            {
                _history.Add(new ClosedLoopFiring(entry, new PoolDispatchAttempt(false, "DispatchFailed", null)));
            }

            LogFiringFailed(entry.CircuitId, entry.TriggerSimTimeSeconds, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Closed-loop fired circuit {CircuitId} for {TargetKw} kW: attempted={Attempted} achieved={AchievedKw} kW refusal={RefusalReason}")]
    private partial void LogFired(uint circuitId, float targetKw, bool attempted, float achievedKw, string? refusalReason);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Closed-loop firing for circuit {CircuitId} scheduled at {TriggerSimTimeSeconds}s failed: {Reason}")]
    private partial void LogFiringFailed(uint circuitId, long triggerSimTimeSeconds, string reason);
}
