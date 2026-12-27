using Contracts.V1;
using Vpp.Dispatch;
using Vpp.Ingest.Storage;
using Vpp.Pooling;
using Vpp.Rules;

namespace Vpp.Ingest;

/// <summary>Body of <c>POST /dispatch</c> - decision 0055's scripted-test-driver surface.</summary>
internal sealed record DispatchRequest(
    uint[] DeviceIds, float SetpointKw, long StartTimeSeconds, uint DurationSeconds);

/// <summary>
/// HTTP-facing projection of <see cref="DispatchOutcome"/>. Not the protobuf <c>DispatchCommand</c>
/// directly - this endpoint's contract is "what happened to each device," not a copy of the wire
/// message, and keeping it a plain record sidesteps any question of how System.Text.Json would
/// render a generated protobuf type.
/// </summary>
internal sealed record DispatchOutcomeResponse(uint DeviceId, ulong? CommandId, string Denial)
{
    public static DispatchOutcomeResponse From(DispatchOutcome outcome) => new(
        outcome.DeviceId, outcome.Command?.CommandId, outcome.Denial.ToString());
}

/// <summary>Body of <c>POST /dispatch/pool/{circuitId}</c> - decision 0058's aggregate surface.</summary>
internal sealed record DispatchTargetRequest(float TargetKw, long StartTimeSeconds, uint DurationSeconds);

/// <summary>
/// HTTP-facing projection of <see cref="DispatchTargetResult"/>, or of a circuit's pool refusing
/// the request outright (<see cref="Attempted"/> false) before any device was ever tried -
/// decision 0057's <c>CircuitConstrained</c> exclusion, an ineligible aggregation, or no
/// eligible device on the circuit at all.
/// </summary>
internal sealed record DispatchTargetResponse(
    uint CircuitId,
    bool Attempted,
    string? RefusalReason,
    float TargetKw,
    float AchievedKw,
    float ShortfallKw,
    DispatchOutcomeResponse[] Outcomes)
{
    public static DispatchTargetResponse Refused(uint circuitId, float targetKw, string reason) =>
        new(circuitId, Attempted: false, reason, targetKw, AchievedKw: 0f, ShortfallKw: targetKw, []);

    public static DispatchTargetResponse From(uint circuitId, DispatchTargetResult result) => new(
        circuitId,
        Attempted: true,
        RefusalReason: null,
        result.TargetKw,
        result.AchievedKw,
        result.ShortfallKw,
        [.. result.Outcomes.Select(DispatchOutcomeResponse.From)]);
}

/// <summary>HTTP-facing projection of <see cref="ClosedLoopFiring"/> - decision 0060.</summary>
internal sealed record ClosedLoopFiringResponse(
    uint CircuitId,
    long TriggerSimTimeSeconds,
    float TargetKw,
    uint DurationSeconds,
    bool Attempted,
    string? RefusalReason,
    float? AchievedKw,
    float? AcceptedKw,
    int IssuedCount,
    int AcknowledgedCount)
{
    public static ClosedLoopFiringResponse From(ClosedLoopFiring firing, EventHistory history)
    {
        int issued = 0;
        int acknowledged = 0;
        float acceptedKw = 0;
        foreach (DispatchOutcome outcome in firing.Attempt.Result?.Outcomes ?? [])
        {
            if (outcome.Command is not { } command)
            {
                continue;
            }

            issued++;
            if (history.FindAcknowledgement(command.CommandId) is { } ack && ack.DeviceId == command.DeviceId)
            {
                acknowledged++;
                if (ack.Result is DispatchResult.Accepted or DispatchResult.Partial)
                {
                    acceptedKw += Math.Abs(ack.AcceptedKw);
                }
            }
        }

        return new(firing.Entry.CircuitId, firing.Entry.TriggerSimTimeSeconds, firing.Entry.TargetKw,
            firing.Entry.DurationSeconds, firing.Attempt.Attempted, firing.Attempt.RefusalReason,
            firing.Attempt.Result?.AchievedKw, acknowledged > 0 ? acceptedKw : null, issued, acknowledged);
    }
}

/// <summary>
/// HTTP-facing projection of <see cref="EligibilityResult"/> - same reasoning as
/// <see cref="DispatchOutcomeResponse"/>: reason codes render as strings, not raw enum ints.
/// </summary>
internal sealed record EligibilityResultResponse(
    uint DeviceId, bool IsEligible, string[] Reasons)
{
    public static EligibilityResultResponse From(EligibilityResult result) => new(
        result.DeviceId, result.IsEligible, [.. result.Reasons.Select(r => r.ToString())]);
}

/// <summary>
/// HTTP-facing projection of <see cref="Pool"/> - same reasoning as
/// <see cref="EligibilityResultResponse"/>: reason codes render as strings, not raw enum ints.
/// </summary>
internal sealed record PoolResponse(
    uint CircuitId,
    uint[] DeviceIds,
    int EligibleFacilityCount,
    double EligibleCapacityKw,
    bool AggregationEligible,
    string[] AggregationReasons,
    bool CircuitConstrained,
    bool AtRisk,
    bool IsPoolable)
{
    public static PoolResponse From(Pool pool) => new(
        pool.CircuitId,
        [.. pool.DeviceIds],
        pool.Aggregation.EligibleFacilityCount,
        pool.Aggregation.EligibleCapacityKw,
        pool.Aggregation.IsEligible,
        [.. pool.Aggregation.Reasons.Select(r => r.ToString())],
        pool.CircuitConstrained,
        pool.AtRisk,
        pool.IsPoolable);
}

/// <summary>HTTP-facing projection of <see cref="DeviceReadingRow"/> for PLAN-phase2.md 4's replay view.</summary>
internal sealed record HistoricalReadingResponse(
    uint DeviceId, uint CircuitId, long SimTimeSeconds, float PowerKw, float StateOfChargeFraction)
{
    public static HistoricalReadingResponse From(DeviceReadingRow row) => new(
        row.DeviceId, row.CircuitId, row.SimTimeSeconds, row.PowerKw, row.StateOfChargeFraction);
}
