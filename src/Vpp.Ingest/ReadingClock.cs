using Vpp.Fleet;

namespace Vpp.Ingest;

/// <summary>
/// Readings and clock messages arrive separately, so at high speed a batch often lands just before
/// the clock message for its own second. Those readings are live (decision 0081).
/// </summary>
internal static class ReadingClock
{
    /// <summary>How far ahead of the clock a reading may be. Anything further belongs to an earlier run.</summary>
    private const long LeadSeconds = 60;

    internal static bool IsFromAnotherRun(this DeviceSnapshot reading, long now) => reading.LastSimTimeSeconds > now + LeadSeconds;
}
