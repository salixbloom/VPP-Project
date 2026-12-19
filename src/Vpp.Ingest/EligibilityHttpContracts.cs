using Vpp.Rules;

namespace Vpp.Ingest;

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
