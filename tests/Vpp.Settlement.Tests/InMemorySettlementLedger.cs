using System.Collections.Concurrent;
using Vpp.Settlement;

namespace Vpp.Settlement.Tests;

/// <summary>
/// A reference <see cref="ISettlementLedger"/> for tests that do not need a real database -
/// mirrors <c>Vpp.Ingest.Tests.FakeStores</c>'s role for <c>ITelemetryStore</c>. First write for a
/// (device, service, interval start) key wins; a later write with the same key is a no-op, the
/// same idempotency <see cref="ISettlementLedger"/> itself requires - exercised here without
/// Docker, and against a real Postgres-backed implementation in <c>Integration.Tests</c>.
/// </summary>
internal sealed class InMemorySettlementLedger : ISettlementLedger
{
    private readonly ConcurrentDictionary<(uint DeviceId, string Service, long IntervalStartSeconds), LedgerEntry> _entries = [];

    public Task AppendAsync(LedgerEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _entries.TryAdd((entry.DeviceId, entry.Service, entry.IntervalStartSeconds), entry);
        return Task.CompletedTask;
    }

    public IReadOnlyList<LedgerEntry> AllEntries => [.. _entries.Values];
}
