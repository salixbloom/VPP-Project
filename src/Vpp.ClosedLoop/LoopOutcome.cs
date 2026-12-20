using Contracts.V1;
using Vpp.Bidding;
using Vpp.Settlement;

namespace Vpp.ClosedLoop;

/// <summary>Everything one <see cref="ClosedLoopOrchestrator.Run"/> call produced, for one device.</summary>
public sealed record LoopOutcome(
    IReadOnlyList<Bid> Bids,
    IReadOnlyList<Award> Awards,
    IReadOnlyList<SettlementStatement> Statements,
    IReadOnlyList<LedgerEntry> LedgerEntries,
    IReadOnlyList<ChargeHour> ChargeHours,
    IReadOnlyList<UtilityEventPayment> UtilityPayments);
