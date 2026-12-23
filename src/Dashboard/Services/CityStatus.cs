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
    public static string Result(this LiveEventDto call) => call.Status switch
    {
        "Scheduled" => "Upcoming",
        "Issuing" => "Starting",
        "Measured" when call is { MeasuredKw: { } kw, TargetKw: > 0 } =>
            $"Measured · {((double)kw / call.TargetKw * 100).ToString("F0", CultureInfo.InvariantCulture)}% of target",
        _ => call.Status,
    };

    /// <summary>Which colored marker goes beside the words.</summary>
    public static string Tone(this LiveEventDto call) =>
        call.IsActive() ? "active" : call.IsProblem() ? "bad" : call.IsUpcoming() ? "upcoming"
        : call.Status == "Measured" ? "good" : "neutral";
}

/// <summary>Works out whether anything needs the operator's attention, in plain words.</summary>
internal static class CityStatus
{
    /// <summary>Batteries need a moment to respond before a shortfall means anything.</summary>
    private const int CallSettlingSeconds = 180;
    private const int RecentSeconds = 3600;

    public static IReadOnlyList<string> Problems(CityState city, SimControlStatusDto? control, bool controlSilent)
    {
        List<string> problems = [];
        if (controlSilent)
        {
            problems.Add("The simulation is not responding");
        }

        problems.AddRange(city.Silent.Select(service => $"The {service} is not responding"));
        if (control?.CommsOutage == true)
        {
            problems.Add("Communications outage: readings are not arriving");
        }
        else if (city.Stalled && !controlSilent && city.Silent.Count == 0 && control is { Paused: false, Completed: false })
        {
            problems.Add("Readings have stopped updating");
        }

        if (city.Mix is { } mix)
        {
            int devices = mix.Kinds.Sum(row => row.Devices);
            int missing = devices - mix.Kinds.Sum(row => row.Reporting);
            // A few late readings are normal; one device in fifty is not.
            if (missing * 50 > devices)
            {
                problems.Add($"{missing.ToString("N0", CultureInfo.InvariantCulture)} of {devices.ToString("N0", CultureInfo.InvariantCulture)} devices are not reporting");
            }

            if (mix.ConstrainedCircuits is { Count: > 0 } strained)
            {
                problems.Add(strained.Count == 1 ? $"Circuit {strained[0]} is overloaded" : $"{strained.Count} circuits are overloaded");
            }
        }

        if (city.Events is { } feed)
        {
            LiveEventDto[] settled = [.. feed.Events.Where(call => call.IsActive()
                && feed.SimTimeSeconds >= call.TriggerSimTimeSeconds + CallSettlingSeconds)];
            // Compare only when every running call has settled: supply is known for the city, not per call.
            if (city.Mix is not null && settled.Length > 0 && settled.Length == feed.Events.Count(call => call.IsActive()))
            {
                double target = settled.Sum(call => (double)call.TargetKw);
                double actual = city.Mix.Kinds.Sum(row => row.VppSupplyKw);
                if (actual < 0.9 * target)
                {
                    problems.Add($"The VPP is {(target - actual).ToString("F0", CultureInfo.InvariantCulture)} kW short of its target");
                }
            }

            problems.AddRange(feed.Events.Where(call => call.IsProblem() && call.TriggerSimTimeSeconds >= feed.SimTimeSeconds - RecentSeconds)
                .Select(call => $"A call on circuit {call.CircuitId} was not delivered"));
        }

        return problems;
    }
}
