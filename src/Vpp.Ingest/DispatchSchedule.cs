using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vpp.Ingest;

/// <summary>
/// One scheduled "deliver X kW from this circuit" request - <c>PLAN-phase2.md</c> 2.8's "scripted
/// test driver issues dispatch targets on a schedule or from scenario files" (decision 0060).
/// Deliberately distinct from <c>Sim.Host</c>'s own <c>ScenarioFile</c>/<c>ScenarioDefinition</c>:
/// those configure the simulated world (city, weather, grid signals); this configures when the
/// VPP itself decides to dispatch - a different concern, driven by the same sim clock.
/// </summary>
/// <param name="CircuitId">The circuit to request from.</param>
/// <param name="TriggerSimTimeSeconds">The sim time at or after which this fires.</param>
/// <param name="TargetKw">The aggregate discharge magnitude to request.</param>
/// <param name="DurationSeconds">How long the resulting commands should run.</param>
internal sealed record DispatchScheduleEntry(
    uint CircuitId, long TriggerSimTimeSeconds, float TargetKw, uint DurationSeconds,
    MarketCallTerms? Market = null);

internal sealed record MarketCallTerms(string Product, ulong BidId, float ForecastKw,
    decimal ClearingPriceUsd, decimal RealTimePriceUsdPerMwh = 0);

/// <summary>The values <see cref="MarketCallTerms.Product"/> takes for a scheduled call.</summary>
internal static class MarketProducts
{
    internal const string UtilityEvent = "UtilityEvent";
    internal const string DayAheadEnergy = "DayAheadEnergy";
    internal const string Capacity = "Capacity";
    internal const string Reserves = "Reserves";
}

/// <summary>
/// An ordered set of <see cref="DispatchScheduleEntry"/>, driving <see cref="ClosedLoopDriver"/>.
/// </summary>
internal sealed class DispatchSchedule
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    private readonly IReadOnlyList<DispatchScheduleEntry> _entries;

    public DispatchSchedule(IEnumerable<DispatchScheduleEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries = [.. entries.OrderBy(entry => entry.TriggerSimTimeSeconds)];
    }

    /// <summary>Every entry, in trigger order.</summary>
    public IReadOnlyList<DispatchScheduleEntry> Entries => _entries;

    /// <summary>
    /// Entries from <paramref name="alreadyFiredCount"/> onward whose trigger time has arrived by
    /// <paramref name="simTimeSeconds"/>. Pure - no clock, no dispatcher, no I/O - so
    /// <see cref="ClosedLoopDriver"/>'s "what is due right now" logic is testable on its own,
    /// independent of the async publish it then triggers.
    /// </summary>
    public IReadOnlyList<DispatchScheduleEntry> DueSince(long simTimeSeconds, int alreadyFiredCount)
    {
        List<DispatchScheduleEntry> due = [];
        for (int index = alreadyFiredCount;
            index < _entries.Count && _entries[index].TriggerSimTimeSeconds <= simTimeSeconds;
            index++)
        {
            due.Add(_entries[index]);
        }

        return due;
    }

    /// <summary>Loads a UTF-8 JSON array of entries, camelCase field names.</summary>
    public static DispatchSchedule Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string json = File.ReadAllText(path);
        DispatchScheduleEntry[] entries = JsonSerializer.Deserialize<DispatchScheduleEntry[]>(json, JsonOptions)
            ?? throw new FormatException($"Dispatch schedule at '{path}' deserialized to null.");

        return new DispatchSchedule(entries);
    }
}
