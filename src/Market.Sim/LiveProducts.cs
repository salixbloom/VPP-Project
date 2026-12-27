namespace Market.Sim;

/// <summary>Product names as they appear in configuration, the ingest feeds and the ledger.</summary>
internal static class LiveProducts
{
    internal const string Capacity = "Capacity";
    internal const string DayAheadEnergy = "DayAheadEnergy";
    internal const string Reserves = "Reserves";
    internal const string UtilityEvent = "UtilityEvent";
    internal const string Access = "Access";
    internal const string Emergency = "Emergency";

    /// <summary>Whether the product is sold in whole clock hours.</summary>
    internal static bool IsHourly(string product) => product is DayAheadEnergy or Reserves;
}
