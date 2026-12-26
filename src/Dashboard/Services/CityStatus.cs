using System.Globalization;

namespace Dashboard.Services;

/// <summary>The VPP calls in the order an operator needs them: running, then next up, then most recent.</summary>
internal static class VppCalls
{
    public static long EndSeconds(this LiveEventDto call) => call.TriggerSimTimeSeconds + call.DurationSeconds;
    public static bool IsActive(this LiveEventDto call) => call.Status == "Active";
    public static bool IsUpcoming(this LiveEventDto call) => call.Status is "Scheduled" or "Issuing";
    public static bool IsProblem(this LiveEventDto call) => call.Status is "Refused" or "Failed" or "No devices dispatched";

    public static LiveEventDto[] Ordered(LiveEventFeedDto? feed) => feed is null ? [] :
        [.. feed.Events.OrderBy(call => call.IsActive() ? 0 : call.IsUpcoming() ? 1 : 2)
            .ThenBy(call => call.IsActive() || call.IsUpcoming() ? call.TriggerSimTimeSeconds : -call.TriggerSimTimeSeconds)
            .ThenBy(call => call.CircuitId)];

    /// <summary>The status in plain words, with the share of the target delivered once it is measured.</summary>
    public static string Result(this LiveEventDto call, bool activeShort = false) => call.Status switch
    {
        "Active" when activeShort => "Active · short",
        "Scheduled" => "Upcoming",
        "Issuing" => "Starting",
        "Measured" when call is { MeasuredKw: { } kw, TargetKw: > 0 } =>
            $"Measured: {((double)kw / call.TargetKw * 100).ToString("F0", CultureInfo.InvariantCulture)}% of target",
        _ => call.Status,
    };

    /// <summary>Which colored marker goes beside the words.</summary>
    public static string Tone(this LiveEventDto call, bool activeShort = false) =>
        call.IsActive() && activeShort ? "bad" : call.IsActive() ? "active" : call.IsProblem() ? "bad" : call.IsUpcoming() ? "upcoming"
        : call.Status == "Measured" ? "good" : "neutral";
}

/// <summary>Works out whether anything needs the operator's attention, in plain words.</summary>
internal static class CityStatus
{
    /// <summary>Batteries need a moment to respond before a shortfall means anything.</summary>
    private const int CallSettlingSeconds = 180;
    private const int RecentSeconds = 3600;
    private const int LookAheadSeconds = 3600;
    private const double EnoughShare = 0.9;

    /// <summary>Whether the figures on screen are the last ones received, not the current ones.</summary>
    public static bool IsStale(CityState city, SimControlStatusDto? control, bool controlSilent) =>
        city.Mix is not null && (controlSilent || control?.CommsOutage == true || city.Silent.Contains(CityState.VppService)
            || (city.Stalled && control is { Paused: false, Completed: false }));

    /// <summary>A few late readings are normal; one device in fifty is not.</summary>
    public static bool ManyMissing(PowerMixDto mix) =>
        mix.Kinds.Sum(row => row.Devices - row.Reporting) * 50 > mix.Kinds.Sum(row => row.Devices);

    /// <summary>How far the running calls are below their target, or null while they meet it or are still settling.</summary>
    public static double? ShortfallKw(CityState city)
    {
        if (city.Events is not { } feed || city.Mix is null)
        {
            return null;
        }

        // Compare only when every running call has settled: supply is known for the city, not per call.
        LiveEventDto[] active = [.. feed.Events.Where(call => call.IsActive())];
        if (active.Length == 0 || active.Any(call => feed.SimTimeSeconds < call.TriggerSimTimeSeconds + CallSettlingSeconds))
        {
            return null;
        }

        double target = active.Sum(call => (double)call.TargetKw);
        double actual = city.Mix.Kinds.Sum(row => row.VppSupplyKw);
        return actual < EnoughShare * target ? target - actual : null;
    }

    /// <summary>What a coming call's circuit could supply now, when that is not enough for the call.</summary>
    public static float? TooLittleFor(CityState city, LiveEventDto call) =>
        call.Status == "Scheduled" && city.Mix is { } mix && call.TriggerSimTimeSeconds <= mix.SimTimeSeconds + LookAheadSeconds
        // Batteries already at work on the circuit are not counted as available.
        && city.Events?.Events.Any(other => other.IsActive() && other.CircuitId == call.CircuitId) != true
        && city.AvailableByCircuit is { } circuits && circuits.TryGetValue(call.CircuitId, out float available)
        && available < EnoughShare * call.TargetKw ? available : null;

    /// <summary>Things that will go wrong unless someone acts. Nothing is wrong yet.</summary>
    public static IReadOnlyList<string> Cautions(CityState city, SimClock clock) =>
        [.. city.Events?.GridAlert is { } alert ? new[] { $"Grid alert: {alert}" } : [],
            .. VppCalls.Ordered(city.Events).Where(call => TooLittleFor(city, call) is not null)
            .Select(call => $"Shortfall likely: circuit {call.CircuitId}, {clock.At(call.TriggerSimTimeSeconds)}")];

    /// <summary>What the VPP is doing while no call is running.</summary>
    public static string BetweenCalls(PowerMixDto? mix) => mix?.Kinds.FirstOrDefault(row => row.Kind == "Battery") switch
    {
        { VppDrawKw: > 0 and double kw } => $"charging {kw.ToString("N0", CultureInfo.InvariantCulture)} kW",
        { Held: > 0 } => "holding charge",
        _ => "standby",
    };

    public static IReadOnlyList<string> Problems(CityState city, SimControlStatusDto? control, bool controlSilent)
    {
        List<string> problems = [];
        if (controlSilent)
        {
            problems.Add("Simulation: not responding");
        }

        problems.AddRange(city.Silent.Select(service => $"{service}: not responding"));
        if (control?.CommsOutage == true)
        {
            problems.Add("Comms outage: no readings");
        }
        else if (city.Stalled && !controlSilent && city.Silent.Count == 0 && control is { Paused: false, Completed: false })
        {
            problems.Add("Readings: stopped");
        }

        if (control is { HomesWithoutPower: > 0 and int dark })
        {
            problems.Add($"Homes without power: {dark.ToString("N0", CultureInfo.InvariantCulture)}");
        }

        if (city.Mix is { } mix)
        {
            if (ManyMissing(mix))
            {
                int devices = mix.Kinds.Sum(row => row.Devices);
                int missing = devices - mix.Kinds.Sum(row => row.Reporting);
                problems.Add($"Devices offline: {missing.ToString("N0", CultureInfo.InvariantCulture)} of {devices.ToString("N0", CultureInfo.InvariantCulture)}");
            }

            if (mix.ConstrainedCircuits is { Count: > 0 } strained)
            {
                problems.Add(strained.Count == 1 ? $"Overloaded: circuit {strained[0]}" : $"Overloaded: {strained.Count} circuits");
            }
        }

        if (city.Events is { } feed)
        {
            if (ShortfallKw(city) is { } shortfall)
            {
                problems.Add($"VPP short by: {shortfall.ToString("F0", CultureInfo.InvariantCulture)} kW");
            }

            problems.AddRange(feed.Events.Where(call => call.IsProblem() && call.TriggerSimTimeSeconds >= feed.SimTimeSeconds - RecentSeconds)
                .Select(call => $"Call failed: circuit {call.CircuitId}"));
        }

        return problems;
    }
}
