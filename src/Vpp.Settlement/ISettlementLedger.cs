namespace Vpp.Settlement;

/// <summary>
/// PLAN-phase2.md 3.6: the append-only settlement ledger. Deliberately has no update or delete
/// method at all - "no code path updates or deletes ledger rows" is therefore enforced by this
/// interface's own shape, not by a convention implementers have to remember.
/// </summary>
public interface ISettlementLedger
{
    /// <summary>
    /// Appends one entry. Writing the same (device, service, interval) key twice is a no-op, the
    /// same idempotency decision 0053 already requires of telemetry storage - settlement must
    /// survive a restart mid-interval without creating a duplicate or losing the first write.
    /// </summary>
    Task AppendAsync(LedgerEntry entry, CancellationToken cancellationToken);
}
