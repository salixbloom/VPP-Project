using Contracts.V1;
using Shouldly;
using Vpp.Ingest;
using Xunit;

namespace Vpp.Ingest.Tests;

/// <summary>
/// Covers the folding logic in <see cref="IngestState"/>. Worth testing on its own because the
/// monotonic guarantee is not obvious from the shape of the code: it exists because MQTT at QoS 0
/// may deliver an older batch after a newer one, and reported progress must not go backwards.
/// </summary>
[Trait("Category", "Unit")]
public sealed class IngestStateTests
{
    private static TelemetryBatch Batch(ulong sequence, long simTime, int readings = 1)
    {
        var batch = new TelemetryBatch
        {
            CircuitId = 1,
            Sequence = sequence,
            SimTimeSeconds = simTime,
        };

        for (int i = 0; i < readings; i++)
        {
            batch.Readings.Add(new DeviceReading
            {
                DeviceId = (uint)(i + 1),
                SimTimeSeconds = simTime,
                PowerKw = 1.0f,
            });
        }

        return batch;
    }

    [Fact]
    public void A_fresh_state_has_seen_nothing()
    {
        var state = new IngestState();

        state.Batches.ShouldBe(0);
        state.Readings.ShouldBe(0);
        state.Snapshot().Circuits.ShouldBeEmpty();
    }

    [Fact]
    public void Recording_counts_batches_and_readings()
    {
        var state = new IngestState();

        state.Record(1, Batch(sequence: 1, simTime: 5, readings: 3));
        state.Record(1, Batch(sequence: 2, simTime: 10, readings: 2));

        state.Batches.ShouldBe(2);
        state.Readings.ShouldBe(5);

        IngestSnapshot snapshot = state.Snapshot();
        snapshot.Circuits.Count.ShouldBe(1);
        snapshot.Circuits[0].CircuitId.ShouldBe(1u);
        snapshot.Circuits[0].Batches.ShouldBe(2);
        snapshot.Circuits[0].LastSequence.ShouldBe(2ul);
        snapshot.Circuits[0].LastSimTimeSeconds.ShouldBe(10);
    }

    /// <summary>
    /// The reason the folding uses <c>Math.Max</c> rather than last-write-wins. Without it a
    /// reordered delivery would make ingest report that it had regressed.
    /// </summary>
    [Fact]
    public void An_out_of_order_batch_does_not_rewind_reported_progress()
    {
        var state = new IngestState();

        state.Record(1, Batch(sequence: 7, simTime: 70));
        state.Record(1, Batch(sequence: 3, simTime: 30));

        CircuitSnapshot circuit = state.Snapshot().Circuits.Single();

        circuit.LastSequence.ShouldBe(7ul, "a late older batch must not lower the high-water mark");
        circuit.LastSimTimeSeconds.ShouldBe(70);

        // It is still counted: it arrived, and dropping it from the totals would hide traffic.
        circuit.Batches.ShouldBe(2);
        state.Batches.ShouldBe(2);
    }

    [Fact]
    public void Circuits_are_tracked_separately_and_ordered_by_id()
    {
        var state = new IngestState();

        state.Record(9, Batch(sequence: 1, simTime: 10));
        state.Record(2, Batch(sequence: 4, simTime: 40));
        state.Record(9, Batch(sequence: 2, simTime: 20));

        IngestSnapshot snapshot = state.Snapshot();

        snapshot.Circuits.Select(c => c.CircuitId).ShouldBe([2u, 9u]);
        snapshot.Circuits.Single(c => c.CircuitId == 9).Batches.ShouldBe(2);
        snapshot.Circuits.Single(c => c.CircuitId == 2).LastSequence.ShouldBe(4ul);
        state.Batches.ShouldBe(3);
    }

    [Fact]
    public void Recording_a_null_batch_throws()
    {
        var state = new IngestState();

        Should.Throw<ArgumentNullException>(() => state.Record(1, null!));
    }

    /// <summary>
    /// The MQTT client may deliver concurrently, so the counters must not lose increments. This is
    /// a real concurrency check rather than a sequential loop: a non-atomic <c>_batches++</c>
    /// passes the sequential version and fails this one.
    /// </summary>
    [Fact]
    public async Task Concurrent_recording_loses_no_batches()
    {
        var state = new IngestState();
        const int Workers = 8;
        const int PerWorker = 250;

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < PerWorker; i++)
            {
                state.Record((uint)(w % 3), Batch(sequence: (ulong)i, simTime: i, readings: 2));
            }
        })));

        state.Batches.ShouldBe(Workers * PerWorker);
        state.Readings.ShouldBe(Workers * PerWorker * 2);
        state.Snapshot().Circuits.Sum(c => c.Batches).ShouldBe(Workers * PerWorker);
    }
}
