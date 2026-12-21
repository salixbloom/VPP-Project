using Contracts.V1;
using Vpp.Dispatch;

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
