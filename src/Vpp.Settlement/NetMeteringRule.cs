using Contracts.V1;

namespace Vpp.Settlement;

/// <summary>
/// PLAN-phase2.md 3.6: "net metering as a per-device flag with the retail rate from EIA-861."
/// <para>
/// A net-metered device's excess generation is already credited through its ordinary utility
/// bill at the retail rate - that billing happens in Avista's own systems, entirely outside this
/// solution. Paying it wholesale energy revenue too would be the double payment 3.6's own test
/// names, so <see cref="IsPayable"/> is the gate that keeps a wholesale energy
/// <see cref="LedgerEntry"/> from ever being written for one. <see cref="RetailCreditUsd"/> is a
/// separate, informational calculation of what that existing retail-side credit is worth - never
/// written to this solution's wholesale ledger, which is why it returns a plain amount rather
/// than a <see cref="LedgerEntry"/>.
/// </para>
/// </summary>
public static class NetMeteringRule
{
    /// <summary>
    /// False for a net-metered device's day-ahead or real-time energy - the only two products a
    /// retail net-metering credit already covers. Capacity and reserves are always payable
    /// regardless of net metering, since nothing about standing by for the wholesale market is
    /// compensated by a retail energy credit.
    /// </summary>
    public static bool IsPayable(bool netMetered, MarketProduct product) =>
        !netMetered || product is not (MarketProduct.DayAheadEnergy or MarketProduct.RealTimeEnergy);

    /// <summary>
    /// What a net-metered device's retail-side credit is worth for <paramref name="measuredKwh"/>
    /// at <paramref name="retailRateUsdPerKwh"/> - informational only, per the type's own remarks.
    /// </summary>
    public static decimal RetailCreditUsd(decimal measuredKwh, decimal retailRateUsdPerKwh) =>
        measuredKwh * retailRateUsdPerKwh;
}
