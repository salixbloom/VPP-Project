namespace Vpp.Ingest;

/// <summary>
/// The latest sim time seen on <c>sim/clock</c>. Decision 0054: fleet-state freshness is computed
/// against the simulation's own clock, never wall time (decision 0003), so something has to track
/// it - this is that something, shared between the clock subscriber and the <c>/fleet</c> endpoint.
/// </summary>
internal sealed class ClockTracker
{
    private long _simTimeSeconds;

    /// <summary>The most recent sim time reported on the clock broadcast, or 0 before any arrives.</summary>
    public long SimTimeSeconds => Interlocked.Read(ref _simTimeSeconds);

    /// <summary>
    /// Raised after an actual advance, with the new time - decision 0060's
    /// <see cref="ClosedLoopDriver"/> subscribes to this rather than polling, so a scheduled
    /// dispatch fires as soon as sim time reaches it rather than up to a poll interval late.
    /// Never raised for an out-of-order delivery that <see cref="Advance"/> drops.
    /// </summary>
    public event Action<long>? Advanced;

    /// <summary>
    /// Advances the tracked time. Takes the higher of the two values: decision 0048 notes
    /// deliveries can arrive out of order, and reported progress must not go backwards.
    /// </summary>
    public void Advance(long simTimeSeconds)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _simTimeSeconds);
            if (simTimeSeconds <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _simTimeSeconds, simTimeSeconds, current) != current);

        Advanced?.Invoke(simTimeSeconds);
    }
}
