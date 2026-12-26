using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vpp.Ingest;

/// <summary>
/// What the utility tells the VPP the day before a tight day (decision 0096): why power is short, how much there
/// is, what it expects homes to use, and what it pays for help.
/// </summary>
internal sealed record GridNotice
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    /// <summary>The reason, as shown to the operator.</summary>
    public required string Reason { get; init; }

    /// <summary>The most power the grid can supply, per home.</summary>
    public required float GridKwPerHome { get; init; }

    /// <summary>The highest demand per home expected in each hour of the run, from its first hour.</summary>
    public required float[] ExpectedKwPerHome { get; init; }

    /// <summary>Paid to a battery's owner for each kWh it delivers in a call.</summary>
    public decimal EmergencyUsdPerKwh { get; init; } = 2m;

    /// <summary>Paid to an enrolled battery's owner for each day the VPP may use it.</summary>
    public decimal AccessUsdPerDay { get; init; } = 1.5m;

    internal static GridNotice Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        GridNotice notice = JsonSerializer.Deserialize<GridNotice>(File.ReadAllText(path), JsonOptions)
            ?? throw new FormatException($"Grid notice at '{path}' deserialized to null.");
        if (string.IsNullOrWhiteSpace(notice.Reason) || !float.IsFinite(notice.GridKwPerHome) || notice.GridKwPerHome <= 0
            || notice.ExpectedKwPerHome is not { Length: > 0 } || !notice.ExpectedKwPerHome.All(float.IsFinite)
            || notice.EmergencyUsdPerKwh < 0 || notice.AccessUsdPerDay < 0)
        {
            throw new FormatException($"Grid notice at '{path}' needs a reason, a positive gridKwPerHome, finite expectedKwPerHome and nonnegative prices.");
        }

        return notice;
    }
}

/// <summary>When one circuit needs the VPP, and how much.</summary>
/// <param name="StartSeconds">When the call starts.</param>
/// <param name="DurationSeconds">How long it lasts.</param>
/// <param name="TargetKw">The power to deliver throughout.</param>
internal sealed record ReliefPlan(long StartSeconds, uint DurationSeconds, float TargetKw)
{
    /// <summary>The share of the grid limit a circuit is kept under.</summary>
    internal const float SafeShare = 0.85f;

    internal const int HourSeconds = 3600;

    /// <summary>The share of the batteries' usable energy a plan commits. The rest covers forecast error and losses.</summary>
    private const double CommittedShare = 0.85;

    /// <summary>Plans one call over every hour expected to pass the safe share, or null when none is.</summary>
    /// <param name="notice">The utility's notice.</param>
    /// <param name="homes">Homes on the circuit.</param>
    /// <param name="usableKwh">Energy the circuit's enrolled batteries hold above their reserves when full.</param>
    /// <param name="ratedKw">Their combined discharge rating.</param>
    internal static ReliefPlan? For(GridNotice notice, int homes, double usableKwh, double ratedKw)
    {
        float safe = SafeShare * notice.GridKwPerHome;
        int first = Array.FindIndex(notice.ExpectedKwPerHome, kw => kw > safe);
        if (first < 0)
        {
            return null;
        }

        int hours = Array.FindLastIndex(notice.ExpectedKwPerHome, kw => kw > safe) - first + 1;
        double needKw = (notice.ExpectedKwPerHome.Max() - safe) * (double)homes;
        double target = Math.Min(needKw, Math.Min(ratedKw, usableKwh * CommittedShare / hours));
        return target <= 0 ? null : new ReliefPlan((long)first * HourSeconds, (uint)(hours * HourSeconds), (float)target);
    }

    /// <summary>The power each battery may charge at without pushing the circuit past the safe share.</summary>
    internal static float ChargeKw(GridNotice notice, int homes, int batteries, long now, float ratedKw)
    {
        long hour = Math.Clamp(now / HourSeconds, 0, notice.ExpectedKwPerHome.Length - 1);
        double spareKw = ((SafeShare * notice.GridKwPerHome) - notice.ExpectedKwPerHome[hour]) * (double)homes;
        return batteries == 0 ? 0f : (float)Math.Clamp(spareKw / batteries, 0, ratedKw);
    }
}
