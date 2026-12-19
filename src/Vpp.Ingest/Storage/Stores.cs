namespace Vpp.Ingest.Storage;

/// <summary>
/// Durable storage for operational telemetry (decision 0053's "separate paths" requirement - never
/// shares an implementation or a table with <see cref="IMeterStore"/>). Implementations must be
/// idempotent under retried writes: decision 0048's QoS 1 retries resend a batch with its original
/// sequence, so the same reading can arrive more than once.
/// </summary>
internal interface ITelemetryStore
{
    /// <summary>Writes one flushed batch of readings. Writing the same reading twice is a no-op.</summary>
    Task WriteAsync(IReadOnlyList<DeviceReadingRow> rows, CancellationToken cancellationToken);
}

/// <summary>Durable storage for settlement meter data. See <see cref="ITelemetryStore"/>'s remarks;
/// the same idempotency requirement applies.</summary>
internal interface IMeterStore
{
    /// <summary>Writes one flushed batch of meter intervals. Writing the same interval twice is a no-op.</summary>
    Task WriteAsync(IReadOnlyList<MeterIntervalRow> rows, CancellationToken cancellationToken);
}
