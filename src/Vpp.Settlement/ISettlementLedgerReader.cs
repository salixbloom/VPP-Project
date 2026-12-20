namespace Vpp.Settlement;

/// <summary>
/// PLAN-phase2.md 4's Money view: reads the ledger back. Its own interface, not a method added to
/// <see cref="ISettlementLedger"/> - that interface's entire point is to expose nothing but
/// appending, so a read capability belongs beside it, not inside it.
/// </summary>
public interface ISettlementLedgerReader
{
    /// <summary>Every entry with an interval starting in <c>[fromSimTimeSeconds, toSimTimeSeconds)</c>, ordered by interval start.</summary>
    Task<IReadOnlyList<LedgerEntry>> ReadAsync(
        long fromSimTimeSeconds, long toSimTimeSeconds, CancellationToken cancellationToken);
}
