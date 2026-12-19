namespace Vpp.Ingest.Storage;

/// <summary>
/// One device reading, flattened out of a <c>TelemetryBatch</c> for storage. Decoupled from the
/// protobuf message so <see cref="ITelemetryStore"/> implementations - including the in-memory
/// fake used by Docker-free tests - never need <c>Contracts.V1</c> types.
/// </summary>
internal readonly record struct DeviceReadingRow(
    uint DeviceId,
    uint CircuitId,
    long SimTimeSeconds,
    float PowerKw,
    float StateOfChargeFraction,
    float TemperatureC,
    bool IsHeartbeat,
    bool UnderDispatch);

/// <summary>One home's settlement interval, flattened out of a <c>MeterBatch</c>.</summary>
internal readonly record struct MeterIntervalRow(
    uint HomeId,
    uint CircuitId,
    long IntervalStartSeconds,
    uint IntervalDurationSeconds,
    double ImportKwh,
    double ExportKwh);
