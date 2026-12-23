namespace Contracts;

/// <summary>What a parsed MQTT topic refers to.</summary>
public enum TopicKind
{
    /// <summary>Not a recognised topic.</summary>
    Unknown = 0,

    /// <summary>The clock broadcast. No circuit.</summary>
    Clock,

    /// <summary>The static registry. No circuit.</summary>
    Registry,

    /// <summary>Per-circuit device telemetry batches.</summary>
    Telemetry,

    /// <summary>Per-circuit meter interval batches.</summary>
    Meters,

    /// <summary>Per-circuit dispatch acknowledgements.</summary>
    Acks,

    /// <summary>Per-circuit grid constraint transitions.</summary>
    Constraints,

    /// <summary>Per-circuit dispatch commands, published by the VPP server.</summary>
    Dispatch,

    /// <summary>How far the VPP has processed. No circuit.</summary>
    Progress,
}

/// <summary>
/// The MQTT topic layout from <c>PLAN.md</c> 0.4. The circuit is the unit of parallelism
/// (decision 0006), so every per-region topic is keyed by circuit id, and ids are
/// <see cref="uint"/> (decision 0005).
/// <para>
/// Topics are built once per region per publish interval, not per message, so the interpolation
/// here is not on a hot path. Parsing is span-based and allocation-free.
/// </para>
/// </summary>
public static class Topics
{
    /// <summary>Clock broadcast: <c>sim/clock</c>.</summary>
    public const string Clock = "sim/clock";

    /// <summary>Static registry: <c>sim/registry</c>.</summary>
    public const string Registry = "sim/registry";

    /// <summary>VPP ingest progress: <c>vpp/progress</c>.</summary>
    public const string Progress = "vpp/progress";

    private const string SimPrefix = "sim/";
    private const string DispatchPrefix = "vpp/dispatch/";

    /// <summary><c>sim/{circuit}/telemetry</c></summary>
    public static string Telemetry(uint circuitId) => $"sim/{circuitId}/telemetry";

    /// <summary><c>sim/{circuit}/meters</c></summary>
    public static string Meters(uint circuitId) => $"sim/{circuitId}/meters";

    /// <summary><c>sim/{circuit}/acks</c></summary>
    public static string Acks(uint circuitId) => $"sim/{circuitId}/acks";

    /// <summary><c>sim/{circuit}/constraints</c></summary>
    public static string Constraints(uint circuitId) => $"sim/{circuitId}/constraints";

    /// <summary><c>vpp/dispatch/{circuit}</c></summary>
    public static string Dispatch(uint circuitId) => $"vpp/dispatch/{circuitId}";

    /// <summary>
    /// Parses a topic produced by this class. Returns false for anything unrecognised - including
    /// wildcards, trailing slashes, a circuit id that is not a plain base-10 <see cref="uint"/>,
    /// and ids with leading zeroes or a sign, since none of those round-trip.
    /// </summary>
    /// <param name="topic">The topic to parse.</param>
    /// <param name="kind">The kind of topic, or <see cref="TopicKind.Unknown"/>.</param>
    /// <param name="circuitId">The circuit id, or zero for topics that carry none.</param>
    public static bool TryParse(string? topic, out TopicKind kind, out uint circuitId)
    {
        kind = TopicKind.Unknown;
        circuitId = 0;

        if (topic is null)
        {
            return false;
        }

        ReadOnlySpan<char> span = topic.AsSpan();

        if (span.SequenceEqual(Clock))
        {
            kind = TopicKind.Clock;
            return true;
        }

        if (span.SequenceEqual(Registry))
        {
            kind = TopicKind.Registry;
            return true;
        }

        if (span.SequenceEqual(Progress))
        {
            kind = TopicKind.Progress;
            return true;
        }

        // vpp/dispatch/{circuit}
        if (span.StartsWith(DispatchPrefix, StringComparison.Ordinal))
        {
            ReadOnlySpan<char> idPart = span[DispatchPrefix.Length..];
            if (!TryParseCircuitId(idPart, out circuitId))
            {
                return false;
            }

            kind = TopicKind.Dispatch;
            return true;
        }

        // sim/{circuit}/{suffix}
        if (!span.StartsWith(SimPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> rest = span[SimPrefix.Length..];
        int slash = rest.IndexOf('/');
        if (slash <= 0)
        {
            return false;
        }

        if (!TryParseCircuitId(rest[..slash], out circuitId))
        {
            return false;
        }

        ReadOnlySpan<char> suffix = rest[(slash + 1)..];
        kind = suffix switch
        {
            "telemetry" => TopicKind.Telemetry,
            "meters" => TopicKind.Meters,
            "acks" => TopicKind.Acks,
            "constraints" => TopicKind.Constraints,
            _ => TopicKind.Unknown,
        };

        if (kind == TopicKind.Unknown)
        {
            circuitId = 0;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Accepts only a canonical base-10 <see cref="uint"/>: no sign, no leading zeroes (except
    /// "0" itself), no whitespace, no separators. Anything else would not round-trip through the
    /// builders above, so it is rejected rather than silently normalised.
    /// </summary>
    private static bool TryParseCircuitId(ReadOnlySpan<char> text, out uint circuitId)
    {
        circuitId = 0;

        if (text.IsEmpty)
        {
            return false;
        }

        if (text.Length > 1 && text[0] == '0')
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return uint.TryParse(text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out circuitId);
    }
}
