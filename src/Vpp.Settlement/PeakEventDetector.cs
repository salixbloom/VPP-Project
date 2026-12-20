namespace Vpp.Settlement;

/// <summary>One detected peak event: loading was at or above the threshold for this span.</summary>
public sealed record PeakEvent(long StartSeconds, long EndSeconds);

/// <summary>
/// PLAN-phase2.md 3.3: "utility calls peak events... its own load threshold." Chosen over
/// reusing <see cref="Vpp.Market.StressCalendar"/>'s top-N-per-season flag: that mechanism ranks
/// a market <em>price</em> series, and <c>SpokaneToday</c> has no market access at all (decision
/// 0056's <c>WholesaleMarketAccess = false</c>) - there is no price series for it to rank. A
/// threshold against the circuit loading this solution already carries
/// (<c>GridConstraint.LoadingFraction</c>, decision 0057) needs no such series and matches what a
/// utility's own load-triggered program actually does.
/// <para>
/// Stateful by necessity - a peak event is a <em>span</em>, not a single sample - but otherwise
/// the same "caller feeds samples in order" shape as <see cref="Vpp.Ingest"/>'s subscribers:
/// nothing here reads a clock or a broker itself.
/// </para>
/// </summary>
public sealed class PeakEventDetector
{
    private readonly float _loadingFractionThreshold;
    private readonly List<PeakEvent> _events = [];
    private long? _eventStart;

    public PeakEventDetector(float loadingFractionThreshold)
    {
        if (!float.IsFinite(loadingFractionThreshold) || loadingFractionThreshold < 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(loadingFractionThreshold), loadingFractionThreshold, "Must be finite and nonnegative.");
        }

        _loadingFractionThreshold = loadingFractionThreshold;
    }

    /// <summary>Every event detected so far - closed spans only; an event still in progress is not listed until it ends.</summary>
    public IReadOnlyList<PeakEvent> Events => _events;

    /// <summary>True from the moment the threshold is first crossed until it is observed below it again.</summary>
    public bool InEvent => _eventStart is not null;

    /// <summary>
    /// Feeds one loading-fraction sample, in nondecreasing time order. Crossing at or above the
    /// threshold opens an event (idempotently - a later sample still above threshold extends
    /// nothing, since the end time comes from the sample that drops back below); the first sample
    /// back below it closes the event as [start, this sample's time).
    /// </summary>
    public void Observe(long simTimeSeconds, float loadingFraction)
    {
        if (loadingFraction >= _loadingFractionThreshold)
        {
            _eventStart ??= simTimeSeconds;
        }
        else if (_eventStart is { } start)
        {
            _events.Add(new PeakEvent(start, simTimeSeconds));
            _eventStart = null;
        }
    }
}
