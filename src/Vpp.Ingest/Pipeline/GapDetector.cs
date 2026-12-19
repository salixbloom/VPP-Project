namespace Vpp.Ingest.Pipeline;

/// <summary>What a newly observed sequence number means relative to what this circuit has already
/// shown.</summary>
internal enum SequenceOutcome
{
    /// <summary><c>sequence == last + 1</c>, or the first sequence ever seen for this circuit.</summary>
    Normal,

    /// <summary>
    /// <c>sequence &gt; last + 1</c>: one or more publish intervals were skipped. <see
    /// cref="GapDetector.Observe"/> reports how many via its <c>missing</c> out parameter.
    /// </summary>
    Gap,

    /// <summary>A sequence already recorded for this circuit arrived again.</summary>
    Duplicate,

    /// <summary>
    /// <c>sequence &lt;= highest seen</c>, but not a repeat: a batch that is merely late.
    /// </summary>
    OutOfOrder,
}

/// <summary>
/// Classifies per-circuit sequence numbers for one stream (telemetry or meters - each gets its own
/// instance, since decision 0048 keeps their sequences independent). Decision 0053: because every
/// circuit publishes every interval, including empty ones, the next sequence is always exactly
/// <c>last + 1</c> - there is no "expected rate" to infer, only three ways reality can diverge from
/// that.
/// <para>
/// Not thread-safe: callers serialize access per circuit (the MQTT client in this codebase invokes
/// its receive callback one message at a time), so this class takes no lock.
/// </para>
/// </summary>
internal sealed class GapDetector
{
    /// <summary>
    /// How many of the most recent sequences a circuit remembers, so a late arrival can be told
    /// from a repeat without retaining an unbounded run's worth of history. Generous relative to
    /// how far behind a reconnecting publisher can plausibly be - decision 0048's retries resend
    /// only unconfirmed messages, so a straggler this old is not expected in practice. A late
    /// arrival older than the window is reported as <see cref="SequenceOutcome.OutOfOrder"/> even
    /// if it is actually a repeat; that tradeoff is deliberate; this is an observability signal,
    /// not the de-duplication mechanism - decision 0053 puts real dedup in the database's
    /// <c>ON CONFLICT DO NOTHING</c>.
    /// </summary>
    private const int HistoryWindow = 4096;

    private readonly Dictionary<uint, CircuitTracker> _circuits = [];

    /// <summary>
    /// Records a newly observed sequence for a circuit and classifies it.
    /// </summary>
    /// <param name="circuitId">The circuit the batch came from.</param>
    /// <param name="sequence">The batch's sequence number.</param>
    /// <param name="missing">
    /// When the result is <see cref="SequenceOutcome.Gap"/>, how many sequences were skipped;
    /// zero for every other outcome.
    /// </param>
    public SequenceOutcome Observe(uint circuitId, ulong sequence, out ulong missing)
    {
        missing = 0;

        if (!_circuits.TryGetValue(circuitId, out CircuitTracker? tracker))
        {
            tracker = new CircuitTracker();
            _circuits[circuitId] = tracker;
            tracker.RecordAdvance(sequence);
            return SequenceOutcome.Normal;
        }

        if (sequence == tracker.Highest + 1)
        {
            tracker.RecordAdvance(sequence);
            return SequenceOutcome.Normal;
        }

        if (sequence > tracker.Highest + 1)
        {
            missing = sequence - tracker.Highest - 1;
            tracker.RecordAdvance(sequence);
            return SequenceOutcome.Gap;
        }

        // sequence <= the high-water mark: either a repeat, or a batch that is merely late.
        return tracker.TryRecordLate(sequence) ? SequenceOutcome.OutOfOrder : SequenceOutcome.Duplicate;
    }

    private sealed class CircuitTracker
    {
        private readonly HashSet<ulong> _recent = [];

        public ulong Highest { get; private set; }

        public void RecordAdvance(ulong sequence)
        {
            Highest = sequence;
            _recent.Add(sequence);
            Prune();
        }

        /// <summary>Records a late (non-advancing) sequence. Returns false if already seen.</summary>
        public bool TryRecordLate(ulong sequence) => _recent.Add(sequence);

        private void Prune()
        {
            if (_recent.Count <= HistoryWindow)
            {
                return;
            }

            ulong floor = Highest > HistoryWindow ? Highest - HistoryWindow : 0;
            _recent.RemoveWhere(s => s < floor);
        }
    }
}
