namespace Vpp.Settlement;

/// <summary>PLAN-phase2.md 3.6: "customer share vs VPP share (config percentage)."</summary>
public static class RevenueSplit
{
    /// <summary>
    /// Splits <paramref name="totalUsd"/> into the customer's and the VPP's shares.
    /// <paramref name="customerSharePercent"/> is applied to the customer side and the VPP
    /// receives the exact remainder (<c>total - customer</c>, not a separately rounded
    /// percentage), so the two shares always sum back to <paramref name="totalUsd"/> exactly -
    /// the same "money conservation, every interval, exactly" standard 3.6's own test applies to
    /// the ledger as a whole applies here too.
    /// </summary>
    public static (decimal CustomerShareUsd, decimal VppShareUsd) Split(
        decimal totalUsd, decimal customerSharePercent)
    {
        if (customerSharePercent is < 0m or > 100m)
        {
            throw new ArgumentOutOfRangeException(
                nameof(customerSharePercent), customerSharePercent, "Must be a percentage in [0, 100].");
        }

        decimal customerShare = totalUsd * customerSharePercent / 100m;
        return (customerShare, totalUsd - customerShare);
    }
}
