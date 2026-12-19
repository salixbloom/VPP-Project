using System.Threading.Channels;

namespace Vpp.Ingest.Pipeline;

/// <summary>
/// Drains a channel into periodic batched writes: flush at <paramref name="maxBatch"/> items or
/// after <paramref name="maxDelay"/> since the last flush, whichever comes first. Shared core for
/// both the telemetry and meter write paths (decision 0053) - identical batching behaviour,
/// different row type and sink, so <see cref="Vpp.Ingest.TelemetryWriterService"/> and
/// <see cref="Vpp.Ingest.MeterWriterService"/> are thin <c>BackgroundService</c> wrappers around
/// this.
/// </summary>
internal sealed class BatchDrain<TRow>(
    ChannelReader<TRow> reader,
    Func<IReadOnlyList<TRow>, CancellationToken, Task> flush,
    int maxBatch,
    TimeSpan maxDelay)
{
    /// <summary>
    /// Runs until <paramref name="stoppingToken"/> is cancelled or the channel completes,
    /// flushing whatever is buffered in either case - decision 0053's backpressure design accepts
    /// slower ingest over lost data, which includes not discarding a partial batch at shutdown.
    /// </summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        List<TRow> buffer = new(maxBatch);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                bool channelCompleted = await FillBufferAsync(buffer, stoppingToken).ConfigureAwait(false);

                if (buffer.Count > 0)
                {
                    await flush(buffer, CancellationToken.None).ConfigureAwait(false);
                    buffer.Clear();
                }

                if (channelCompleted)
                {
                    return;
                }
            }
        }
        finally
        {
            if (buffer.Count > 0)
            {
                await flush(buffer, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Fills <paramref name="buffer"/> up to <c>maxBatch</c> or until <c>maxDelay</c>
    /// elapses. Returns true if the channel completed while filling.</summary>
    private async Task<bool> FillBufferAsync(List<TRow> buffer, CancellationToken stoppingToken)
    {
        using CancellationTokenSource timeout =
            CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(maxDelay);

        try
        {
            while (buffer.Count < maxBatch)
            {
                if (!await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
                {
                    return true;
                }

                while (buffer.Count < maxBatch && reader.TryRead(out TRow? item))
                {
                    buffer.Add(item);
                }
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Just the per-flush timeout elapsing - fall through and flush whatever arrived.
        }

        return false;
    }
}
