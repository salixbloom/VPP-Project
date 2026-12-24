using Microsoft.Extensions.Hosting;
using Vpp.Ingest.Pipeline;
using Vpp.Ingest.Storage;

namespace Vpp.Ingest;

/// <summary>
/// Drains <see cref="TelemetrySubscriber"/>'s channel into batched writes to <see
/// cref="ITelemetryStore"/>. Thin wrapper: all the batching/backpressure logic lives in <see
/// cref="BatchDrain{TRow}"/> (decision 0053), shared with <see cref="MeterWriterService"/>.
/// </summary>
internal sealed class TelemetryWriterService(
    IngestChannel<DeviceReadingRow> channel, ITelemetryStore store) : BackgroundService
{
    // Decision 0084: one write at a time was the limit on how fast a large city could run.
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(200);
    private const int MaxBatch = 5000;
    private const int MaxWrites = 8;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        new BatchDrain<DeviceReadingRow>(channel.Reader, store.WriteAsync, MaxBatch, MaxDelay, MaxWrites)
            .RunAsync(stoppingToken);
}

/// <summary>Drains <see cref="MeterSubscriber"/>'s channel into batched writes to <see
/// cref="IMeterStore"/>. See <see cref="TelemetryWriterService"/>'s remarks.</summary>
internal sealed class MeterWriterService(
    IngestChannel<MeterIntervalRow> channel, IMeterStore store) : BackgroundService
{
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(200);
    private const int MaxBatch = 500;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        new BatchDrain<MeterIntervalRow>(channel.Reader, store.WriteAsync, MaxBatch, MaxDelay)
            .RunAsync(stoppingToken);
}
