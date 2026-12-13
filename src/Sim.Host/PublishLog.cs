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
    private readonly Lock _gate = new();
    private long _batches;
    private ulong _lastSequence;
    private string? _lastTraceId;
    private string? _lastSpanId;

    /// <summary>Records a broker acknowledgement and the matching trace fields together.</summary>
    public void Record(ulong sequence, Activity? activity)
    {
        lock (_gate)
        {
            _batches++;
            _lastSequence = sequence;
            _lastTraceId = activity?.TraceId.ToHexString();
            _lastSpanId = activity?.SpanId.ToHexString();
        }
    }

    /// <summary>A snapshot for the diagnostics endpoint.</summary>
    public PublishSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new PublishSnapshot(_batches, _lastSequence, _lastTraceId, _lastSpanId);
        }
    }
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
