namespace Dashboard.Services;

/// <summary>City, circuit or home totals over the device kinds of one power reading.</summary>
internal static class PowerMixTotals
{
    public static double VppSupplyKw(this PowerMixDto mix) => mix.Kinds.Sum(row => row.VppSupplyKw);
    public static int DeviceCount(this PowerMixDto mix) => mix.Kinds.Sum(row => row.Devices);
    public static int MissingCount(this PowerMixDto mix) => mix.Kinds.Sum(row => row.Devices - row.Reporting);
    public static PowerMixRowDto? Batteries(this PowerMixDto mix) => mix.Kinds.FirstOrDefault(row => row.Kind == "Battery");
}
