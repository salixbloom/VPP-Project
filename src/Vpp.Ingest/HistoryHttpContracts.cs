using Vpp.Ingest.Storage;

namespace Vpp.Ingest;

/// <summary>HTTP-facing projection of <see cref="DeviceReadingRow"/> for PLAN-phase2.md 4's replay view.</summary>
internal sealed record HistoricalReadingResponse(
    uint DeviceId, uint CircuitId, long SimTimeSeconds, float PowerKw, float StateOfChargeFraction)
{
    public static HistoricalReadingResponse From(DeviceReadingRow row) => new(
        row.DeviceId, row.CircuitId, row.SimTimeSeconds, row.PowerKw, row.StateOfChargeFraction);
}
