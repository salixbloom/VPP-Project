namespace Dashboard.Services;

/// <summary>Recorded operator projection at an observed simulation time, including each view's own timestamps.</summary>
internal sealed record ReplayFrame(long SimTimeSeconds, MapSnapshot Map,
    IReadOnlyList<DeviceSnapshotDto> Devices, IReadOnlyList<PoolDto> Pools,
    IReadOnlyList<EligibilityResultDto> Eligibility, LiveEventFeedDto Events, LiveForecastDto Forecast,
    IReadOnlyList<LedgerEntryDto> Ledger, CapacitySettlementStatusDto Settlement, IngestStatsDto Ingest,
    PublishStatsDto? Published, PublishLagDto? PublishLag, double? BatchesPerSecond, double? ReadingsPerSecond,
    SimControlStatusDto? Controls = null, UtilityFleetDto? Utility = null);
