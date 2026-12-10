using System.Collections.Concurrent;
using System.Diagnostics;
using Contracts.V1;

namespace Vpp.Ingest;

/// <summary>
/// What ingest has seen, in memory. This exists so the end-to-end test can assert
/// "a batch published by the sim was received by ingest" (<c>PLAN.md</c> 0.6) from outside the
/// process: Aspire runs each service separately, so the test cannot inspect objects directly and
/// needs an observable surface.
/// <para>
/// Deliberately not durable. Persistence to TimescaleDB is Phase 2 (<c>PLAN.md</c> 2.x); storing
/// it here in Phase 0 would invent a schema before the plan calls for one.
/// </para>
/// </summary>
internal sealed class IngestState
{
    private readonly ConcurrentDictionary<uint, CircuitStats> _circuits = new();
    private long _batches;
    private long _readings;

    // The trace the most recent batch arrived on. Recorded because PLAN.md 0.6 asks for a test
    // that "a trace spans sim publish -> ingest receive", and with each service in its own process
    // the only way to check that is to let each side report the ids it saw.
    private string? _lastTraceId;
    private string? _lastParentSpanId;

    /// <summary>Total batches recorded across all circuits.</summary>
    public long Batches => Interlocked.Read(ref _batches);

    /// <summary>Total device readings recorded across all circuits.</summary>
    public long Readings => Interlocked.Read(ref _readings);

    /// <summary>
    /// Records a received batch. Called from the MQTT delivery callback, which MQTTnet may invoke
    /// concurrently, so every mutation here is thread-safe.
    /// </summary>
    public void Record(uint circuitId, TelemetryBatch batch, Activity? activity = null)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (activity is not null)
        {
            // Volatile rather than interlocked: these are diagnostics, read independently of the
            // counters, so a torn pair across two batches is harmless. Claiming they were
            // consistent with each other would need a lock this does not warrant.
            Volatile.Write(ref _lastTraceId, activity.TraceId.ToHexString());
            Volatile.Write(
                ref _lastParentSpanId,
                activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString());
        }

        Interlocked.Increment(ref _batches);
        Interlocked.Add(ref _readings, batch.Readings.Count);

        _circuits.AddOrUpdate(
            circuitId,
            _ => new CircuitStats(1, batch.Sequence, batch.SimTimeSeconds),
            (_, existing) => existing.With(batch));
    }

    /// <summary>A snapshot for the stats endpoint. Ordered by circuit so output is stable.</summary>
    public IngestSnapshot Snapshot() => new(
        Batches,
        Readings,
        Volatile.Read(ref _lastTraceId),
        Volatile.Read(ref _lastParentSpanId),
        _circuits
            .ToArray()
            .OrderBy(kv => kv.Key)
            .Select(kv => new CircuitSnapshot(
                kv.Key, kv.Value.Batches, kv.Value.LastSequence, kv.Value.LastSimTimeSeconds))
            .ToArray());

    private readonly record struct CircuitStats(long Batches, ulong LastSequence, long LastSimTimeSeconds)
    {
        /// <summary>
        /// Folds a batch in. <c>LastSequence</c> keeps the highest sequence seen rather than the
        /// most recent: MQTT at QoS 0 can reorder, and a late-arriving older batch must not make
        /// the reported progress go backwards.
        /// </summary>
        internal CircuitStats With(TelemetryBatch batch) => new(
            Batches + 1,
            Math.Max(LastSequence, batch.Sequence),
            Math.Max(LastSimTimeSeconds, batch.SimTimeSeconds));
    }
}

/// <summary>Ingest totals plus per-circuit detail, as served by the stats endpoint.</summary>
/// <param name="Batches">Total batches received.</param>
/// <param name="Readings">Total device readings received.</param>
/// <param name="LastTraceId">
/// The trace the most recent batch was received on, or null if none has arrived.
/// </param>
/// <param name="LastParentSpanId">
/// The publisher's span id for the most recent batch, or null when the message carried no trace
/// context - which is the signal that propagation is broken rather than merely quiet.
/// </param>
/// <param name="Circuits">Per-circuit detail, ordered by circuit id.</param>
internal sealed record IngestSnapshot(
    long Batches,
    long Readings,
    string? LastTraceId,
    string? LastParentSpanId,
    IReadOnlyList<CircuitSnapshot> Circuits);

/// <summary>What ingest has seen from one circuit.</summary>
/// <param name="CircuitId">The circuit.</param>
/// <param name="Batches">Batches received from it.</param>
/// <param name="LastSequence">The highest batch sequence seen.</param>
/// <param name="LastSimTimeSeconds">The latest simulated time seen.</param>
internal sealed record CircuitSnapshot(
    uint CircuitId, long Batches, ulong LastSequence, long LastSimTimeSeconds);
