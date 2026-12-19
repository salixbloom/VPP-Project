using System.Diagnostics.Metrics;
using System.Threading.Channels;

namespace Vpp.Ingest.Pipeline;

/// <summary>
/// A bounded channel plus the one metric decision 0053's backpressure design depends on: current
/// queue depth. Capacity is generous (decision 0053: 50,000) and <see cref="BoundedChannelFullMode.Wait"/>
/// is deliberate - when the channel is full, <see cref="WriteAsync"/> is where the pipeline slows
/// down instead of dropping or silently buffering unbounded memory. That slowdown is the
/// backpressure; the gauge is what makes it observable rather than only inferable from rising
/// end-to-end latency.
/// </summary>
internal sealed class IngestChannel<T>
{
    public const int Capacity = 50_000;

    private readonly Channel<T> _channel;
#pragma warning disable CA1823 // Kept alive for the duration of the gauge's registration.
    private readonly ObservableGauge<int> _depthGauge;
#pragma warning restore CA1823

    public IngestChannel(Meter meter, string name)
    {
        _channel = Channel.CreateBounded<T>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

        _depthGauge = meter.CreateObservableGauge(
            $"vpp.ingest.{name}.queue_depth",
            () => _channel.Reader.Count,
            "items",
            $"Items buffered for {name}, received but not yet written");
    }

    /// <summary>
    /// Enqueues an item, waiting (applying backpressure) if the channel is full rather than
    /// dropping it.
    /// </summary>
    public ValueTask WriteAsync(T item, CancellationToken cancellationToken) =>
        _channel.Writer.WriteAsync(item, cancellationToken);

    public ChannelReader<T> Reader => _channel.Reader;
}
