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
