using System.Diagnostics;

namespace Sim.Host;

/// <summary>
/// What the publisher last sent, exposed so the end-to-end test can compare the trace the sim
/// published under against the trace ingest received on (<c>PLAN.md</c> 0.6: "a trace spans sim
/// publish → ingest receive").
/// <para>
/// Each service runs in its own process under Aspire, so neither side can see the other's
/// activities. Having both report the ids they saw is what makes the claim checkable.
/// </para>
/// </summary>
internal sealed class PublishLog
{
    private long _batches;
    private string? _lastTraceId;
    private string? _lastSpanId;
    private long _lastSequence;

    /// <summary>Records a publish. Called once per batch from the publisher loop.</summary>
    public void Record(ulong sequence, Activity? activity)
    {
        Interlocked.Increment(ref _batches);
        Interlocked.Exchange(ref _lastSequence, (long)sequence);

        if (activity is not null)
        {
            Volatile.Write(ref _lastTraceId, activity.TraceId.ToHexString());
            Volatile.Write(ref _lastSpanId, activity.SpanId.ToHexString());
        }
    }

    /// <summary>A snapshot for the diagnostics endpoint.</summary>
    public PublishSnapshot Snapshot() => new(
        Interlocked.Read(ref _batches),
        (ulong)Interlocked.Read(ref _lastSequence),
        Volatile.Read(ref _lastTraceId),
        Volatile.Read(ref _lastSpanId));
}

/// <summary>What the publisher has sent.</summary>
/// <param name="Batches">Total batches published.</param>
/// <param name="LastSequence">The sequence number of the most recent batch.</param>
/// <param name="LastTraceId">The trace the most recent batch was published on.</param>
/// <param name="LastSpanId">
/// The publish span id. Ingest should report this as its parent span.
/// </param>
internal sealed record PublishSnapshot(
    long Batches, ulong LastSequence, string? LastTraceId, string? LastSpanId);
