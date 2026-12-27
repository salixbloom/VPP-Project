using Contracts.V1;
using Vpp.Bidding;
using Vpp.Settlement;

namespace Vpp.ClosedLoop.Tests;

/// <summary>Everything one <see cref="ClosedLoopOrchestrator.Run"/> call produced, for one device.</summary>
internal sealed record LoopOutcome(
    IReadOnlyList<Bid> Bids,
    IReadOnlyList<Award> Awards,
    IReadOnlyList<SettlementStatement> Statements,
    IReadOnlyList<LedgerEntry> LedgerEntries,
    IReadOnlyList<ChargeHour> ChargeHours,
    IReadOnlyList<UtilityEventPayment> UtilityPayments);
