using System.Globalization;

namespace Dashboard.Services;

/// <summary>
/// Turns sim seconds into the city's own clock time (decision 0081). A run without a scenario has
/// no calendar, so times fall back to the sim second itself.
/// </summary>
public sealed record SimClock(DateTime? LocalStart)
{
    public static readonly SimClock None = new((DateTime?)null);

    public DateTime? Local(long simTimeSeconds) => LocalStart?.AddSeconds(simTimeSeconds);

    /// <summary>"7:05 AM", or "Tue 7:05 AM" once the run is past its first day.</summary>
    public string At(long simTimeSeconds) => Local(simTimeSeconds) is { } local
        ? local.ToString(local.Date == LocalStart!.Value.Date ? "h:mm tt" : "ddd h:mm tt", CultureInfo.InvariantCulture)
        : $"sim second {simTimeSeconds}";

    /// <summary>A length of sim time in words, rounded to the minute: "2 h 05 min".</summary>
    public static string Length(long seconds)
    {
        long minutes = Math.Max(0, (seconds + 59) / 60);
        return minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60:00} min";
    }
}

/// <summary>City power at one moment, in kW, split by who supplies it, with the share of full sun getting past the clouds.
/// <c>AfterGap</c> marks the first reading after an outage, so nothing is drawn across the time nobody measured.</summary>
public sealed record PowerSample(long SimTimeSeconds, double UsedKw, double SolarKw, double VppKw, double BatteryKw,
    double? SunPercent = null, bool AfterGap = false)
{
    public double GridKw => Math.Max(0, UsedKw - SolarKw - VppKw - BatteryKw);

    public static PowerSample From(PowerMixDto mix, double? sunPercent = null)
    {
        ArgumentNullException.ThrowIfNull(mix);
        double solar = mix.Kinds.Where(row => row.Kind == "SolarPv").Sum(row => row.SupplyKw);
        double vpp = mix.Kinds.Sum(row => row.VppSupplyKw);
        return new(mix.SimTimeSeconds, mix.Kinds.Sum(row => row.DrawKw), solar, vpp,
            mix.Kinds.Where(row => row.Kind != "SolarPv").Sum(row => row.SupplyKw) - vpp, sunPercent);
    }
}

/// <summary>What the run has earned. Null while live settlement is off.</summary>
public sealed record EarningsDto(decimal NetUsd, decimal CustomerUsd, int SettledEvents);

/// <summary>
/// The latest good reading of each figure the operator always sees. A figure keeps its last value
/// when its service stops answering, and <see cref="Silent"/> names that service.
/// </summary>
public sealed record CityState(PowerMixDto? Mix, LiveEventFeedDto? Events, double? AvailableKw, EarningsDto? Earnings,
    IReadOnlyList<PowerSample> History, IReadOnlyList<string> Silent, bool Stalled,
    IReadOnlyDictionary<uint, float>? AvailableByCircuit = null)
{
    internal const string VppService = "VPP service";

    public static readonly CityState Empty = new(null, null, null, null, [], [], false);
}
