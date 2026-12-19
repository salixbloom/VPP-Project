using System.Collections.Concurrent;
using Vpp.Ingest.Storage;

namespace Vpp.Ingest.Tests;

/// <summary>
/// An in-memory <see cref="ITelemetryStore"/> that keeps every row it has been asked to write
/// exactly once, mirroring the real store's <c>ON CONFLICT DO NOTHING</c> idempotency (decision
/// 0053) - so Docker-free tests against <see cref="BatchDrain{TRow}"/> and <see
/// cref="TelemetrySubscriber"/> can assert "stored exactly once" without a real database.
/// </summary>
internal sealed class FakeTelemetryStore : ITelemetryStore
{
    private readonly ConcurrentDictionary<(uint DeviceId, long SimTimeSeconds), DeviceReadingRow> _rows = new();
    private int _writeCalls;

    public IReadOnlyCollection<DeviceReadingRow> Rows => _rows.Values.ToArray();

    /// <summary>How many times <see cref="WriteAsync"/> was called - distinct from how many rows
    /// landed, so a test can check batching behaviour as well as content.</summary>
    public int WriteCalls => Volatile.Read(ref _writeCalls);

    public Task WriteAsync(IReadOnlyList<DeviceReadingRow> rows, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _writeCalls);
        foreach (DeviceReadingRow row in rows)
        {
            _rows[(row.DeviceId, row.SimTimeSeconds)] = row;
        }

        return Task.CompletedTask;
    }
}

/// <summary>See <see cref="FakeTelemetryStore"/>'s remarks; the meter-path equivalent.</summary>
internal sealed class FakeMeterStore : IMeterStore
{
    private readonly ConcurrentDictionary<(uint HomeId, long IntervalStartSeconds), MeterIntervalRow> _rows = new();
    private int _writeCalls;

    public IReadOnlyCollection<MeterIntervalRow> Rows => _rows.Values.ToArray();

    public int WriteCalls => Volatile.Read(ref _writeCalls);

    public Task WriteAsync(IReadOnlyList<MeterIntervalRow> rows, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _writeCalls);
        foreach (MeterIntervalRow row in rows)
        {
            _rows[(row.HomeId, row.IntervalStartSeconds)] = row;
        }

        return Task.CompletedTask;
    }
}
