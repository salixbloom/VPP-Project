using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Shouldly;
using Vpp.Ingest.Pipeline;
using Vpp.Ingest.Storage;
using Xunit;

namespace Vpp.Ingest.Tests;

/// <summary>
/// <see cref="BatchDrain{TRow}"/> is the shared core of decision 0053's write path: Docker-free
/// (<c>AGENTS.md</c>'s boundary rule) because it only needs a channel reader and a delegate, never
/// a real database.
/// </summary>
[Trait("Category", "Unit")]
public sealed class BatchDrainTests
{
    private static Channel<int> BoundedChannel(int capacity = 1000) =>
        Channel.CreateBounded<int>(new BoundedChannelOptions(capacity) { SingleReader = true });

    [Fact]
    public async Task Flushes_as_soon_as_max_batch_is_reached_without_waiting_for_the_delay()
    {
        Channel<int> channel = BoundedChannel();
        List<IReadOnlyList<int>> flushes = [];
        BatchDrain<int> drain = new(
            channel.Reader,
            (batch, _) => { flushes.Add(batch.ToArray()); return Task.CompletedTask; },
            maxBatch: 5,
            maxDelay: TimeSpan.FromSeconds(30)); // Deliberately long: this test must not need it.

        using CancellationTokenSource stop = new();
        Task run = drain.RunAsync(stop.Token);

        for (int i = 0; i < 5; i++)
        {
            await channel.Writer.WriteAsync(i, TestContext.Current.CancellationToken);
        }

        // A spin-wait rather than a fixed delay: the assertion is "this happens promptly", and a
        // flaky sleep-based wait would either be too short under load or needlessly slow.
        await WaitUntil(() => flushes.Count == 1, TimeSpan.FromSeconds(10));

        flushes.Single().ShouldBe([0, 1, 2, 3, 4]);

        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Flushes_after_the_delay_when_the_batch_never_fills()
    {
        Channel<int> channel = BoundedChannel();
        List<IReadOnlyList<int>> flushes = [];
        BatchDrain<int> drain = new(
            channel.Reader,
            (batch, _) => { flushes.Add(batch.ToArray()); return Task.CompletedTask; },
            maxBatch: 1000,
            maxDelay: TimeSpan.FromMilliseconds(100));

        using CancellationTokenSource stop = new();
        Task run = drain.RunAsync(stop.Token);

        await channel.Writer.WriteAsync(42, TestContext.Current.CancellationToken);

        await WaitUntil(() => flushes.Count == 1, TimeSpan.FromSeconds(10));
        flushes.Single().ShouldBe([42]);

        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Flushes_whatever_is_buffered_when_the_channel_completes()
    {
        Channel<int> channel = BoundedChannel();
        List<IReadOnlyList<int>> flushes = [];
        BatchDrain<int> drain = new(
            channel.Reader,
            (batch, _) => { flushes.Add(batch.ToArray()); return Task.CompletedTask; },
            maxBatch: 1000,
            maxDelay: TimeSpan.FromSeconds(30));

        Task run = drain.RunAsync(TestContext.Current.CancellationToken);

        await channel.Writer.WriteAsync(1, TestContext.Current.CancellationToken);
        await channel.Writer.WriteAsync(2, TestContext.Current.CancellationToken);
        channel.Writer.Complete();

        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        flushes.ShouldHaveSingleItem();
        flushes.Single().ShouldBe([1, 2]);
    }

    [Fact]
    public async Task Flushes_whatever_is_buffered_when_cancelled_mid_wait_instead_of_discarding_it()
    {
        // Decision 0053: backpressure accepts slower ingest over lost data, which includes not
        // dropping a partial batch when the service is asked to stop.
        Channel<int> channel = BoundedChannel();
        List<IReadOnlyList<int>> flushes = [];
        TaskCompletionSource firstItemBuffered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BatchDrain<int> drain = new(
            channel.Reader,
            (batch, _) => { flushes.Add(batch.ToArray()); return Task.CompletedTask; },
            maxBatch: 1000,
            maxDelay: TimeSpan.FromSeconds(30));

        using CancellationTokenSource stop = new();
        Task run = drain.RunAsync(stop.Token);

        await channel.Writer.WriteAsync(7, TestContext.Current.CancellationToken);

        // Give the drain loop a moment to have actually read the item into its buffer before the
        // cancellation races it - otherwise this test could pass even if cancellation dropped data,
        // simply because the item had not been dequeued yet.
        await WaitUntil(() => channel.Reader.Count == 0, TimeSpan.FromSeconds(10));

        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => run);
        flushes.ShouldHaveSingleItem();
        flushes.Single().ShouldBe([7]);
    }

    [Fact]
    public async Task Writes_overlap_up_to_the_limit_and_all_finish_before_it_stops()
    {
        Channel<int> channel = BoundedChannel();
        System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource> writes = new();
        System.Collections.Concurrent.ConcurrentBag<int> stored = [];
        BatchDrain<int> drain = new(
            channel.Reader,
            async (batch, _) =>
            {
                TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
                writes.Enqueue(finish);
                await finish.Task;
                foreach (int item in batch)
                {
                    stored.Add(item);
                }
            },
            maxBatch: 2, maxDelay: TimeSpan.FromMilliseconds(20), maxWrites: 3);

        for (int i = 0; i < 10; i++)
        {
            await channel.Writer.WriteAsync(i, TestContext.Current.CancellationToken);
        }

        channel.Writer.Complete();
        Task run = drain.RunAsync(TestContext.Current.CancellationToken);

        // Three batches are being written and a fourth is waiting, which leaves one in the channel.
        await WaitUntil(() => writes.Count == 3 && channel.Reader.Count == 2, TimeSpan.FromSeconds(10));
        run.IsCompleted.ShouldBeFalse();

        for (int finished = 0; finished < 5; finished++)
        {
            TaskCompletionSource? next = null;
            await WaitUntil(() => writes.TryDequeue(out next), TimeSpan.FromSeconds(10));
            next!.SetResult();
        }

        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        stored.Order().ShouldBe(Enumerable.Range(0, 10));
    }

    [Fact]
    public async Task A_failed_write_stops_the_drain_even_when_nothing_else_arrives()
    {
        Channel<int> channel = BoundedChannel();
        BatchDrain<int> drain = new(
            channel.Reader,
            (_, _) => Task.FromException(new InvalidOperationException("database gone")),
            maxBatch: 1, maxDelay: TimeSpan.FromMilliseconds(20), maxWrites: 4);
        await channel.Writer.WriteAsync(1, TestContext.Current.CancellationToken);

        await Should.ThrowAsync<InvalidOperationException>(() => drain.RunAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// PLAN-phase2.md 2.1: "for any interleaving of batches, every reading is stored exactly
    /// once." Several producers enqueue distinct readings concurrently and in an unpredictable
    /// order (real MQTT delivery is exactly this: one callback per message, invoked as messages
    /// arrive); <see cref="BatchDrain{TRow}"/> drains them into <see cref="FakeTelemetryStore"/>,
    /// whose key mirrors the real store's <c>ON CONFLICT</c> target. Fixed seed per
    /// <c>AGENTS.md</c>.
    /// </summary>
    [Fact]
    public async Task Every_reading_is_stored_exactly_once_under_any_interleaving()
    {
        const int Producers = 8;
        const int ReadingsPerProducer = 300;

        using Meter meter = new("test");
        IngestChannel<DeviceReadingRow> channel = new(meter, "test-telemetry");
        FakeTelemetryStore store = new();
        BatchDrain<DeviceReadingRow> drain = new(
            channel.Reader, store.WriteAsync, maxBatch: 37, maxDelay: TimeSpan.FromMilliseconds(20), maxWrites: 4);

        using CancellationTokenSource stop = new();
        Task run = drain.RunAsync(stop.Token);

        CancellationToken ct = TestContext.Current.CancellationToken;
        Task[] producers = Enumerable.Range(0, Producers).Select(producer => Task.Run(async () =>
        {
            for (int i = 0; i < ReadingsPerProducer; i++)
            {
                // Every (deviceId, simTime) pair is unique across all producers and all i, so the
                // expected final row count is exact and collision-free by construction - this test
                // is about interleaving order, not about exercising the dedup path itself (that is
                // GapDetectorTests' and the real store's job).
                uint deviceId = (uint)(producer * ReadingsPerProducer + i);
                await channel.WriteAsync(
                    new DeviceReadingRow(deviceId, 1u, i, deviceId, 0f, 0f, false, false), ct);

                // A deterministic, varying yield pattern (not Random - CA5394, and unneeded for a
                // fixed, reproducible interleaving) so producers genuinely interleave with each
                // other rather than each running to completion before the next starts.
                if ((producer + i) % 4 == 0)
                {
                    await Task.Yield();
                }
            }
        }, ct)).ToArray();

        await Task.WhenAll(producers);
        await WaitUntil(() => store.Rows.Count == Producers * ReadingsPerProducer, TimeSpan.FromSeconds(20));

        store.Rows.Count.ShouldBe(Producers * ReadingsPerProducer);
        store.Rows.Select(r => r.DeviceId).Distinct().Count().ShouldBe(Producers * ReadingsPerProducer);

        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => run);
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new(timeout);
        while (!condition())
        {
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Condition not met within {timeout}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), CancellationToken.None);
        }
    }
}
