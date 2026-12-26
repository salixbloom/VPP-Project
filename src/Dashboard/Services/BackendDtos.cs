namespace Dashboard.Services;

/// <summary>
/// Client-side mirrors of each backend's own HTTP response shapes - property names matching
/// theirs exactly (case-insensitive deserialization handles the PascalCase/camelCase
/// difference). Public, not internal: Razor components are generated as public classes, and a
/// component parameter can never be less accessible than the component itself.
/// </summary>
public sealed record DeviceSnapshotDto(
    uint DeviceId,
    long LastSimTimeSeconds,
    float LastPowerKw,
    float LastStateOfChargeFraction,
    float LastTemperatureC,
    float Confidence,
    float AvailableDischargeKw,
    float AvailableChargeKw,
    bool UnderDispatch = false);

public sealed record EligibilityResultDto(uint DeviceId, bool IsEligible, IReadOnlyList<string> Reasons);

public sealed record PoolDto(
    uint CircuitId,
    IReadOnlyList<uint> DeviceIds,
    int EligibleFacilityCount,
    double EligibleCapacityKw,
    bool AggregationEligible,
    IReadOnlyList<string> AggregationReasons,
    bool CircuitConstrained,
    bool AtRisk,
    bool IsPoolable);

public sealed record UtilityCircuitDto(uint CircuitId, float AvailableKw, float RatedKw,
    IReadOnlyList<uint> DeviceIds);
public sealed record UtilityFleetDto(string Profile, long SimTimeSeconds, IReadOnlyList<UtilityCircuitDto> Circuits);

public sealed record LiveEventDto(uint CircuitId, long TriggerSimTimeSeconds, float TargetKw,
    uint DurationSeconds, string Status, string? RefusalReason, float? AllocatedKw, float? AcceptedKw,
    int IssuedCount, int AcknowledgedCount, int ExpectedHomes, int MeteredHomes,
    decimal? MeasuredKwh, decimal? MeasuredKw, MarketCallDto? Market = null);

public sealed record MarketCallDto(string Product, ulong BidId, float ForecastKw, decimal ClearingPriceUsd,
    decimal RealTimePriceUsdPerMwh = 0);

public sealed record LiveEventFeedDto(string Profile, long SimTimeSeconds, IReadOnlyList<LiveEventDto> Events,
    string? GridAlert = null);

public sealed record AvailabilityPointDto(long SimTimeSeconds, float? ActualKw, long? IssuedAtSeconds,
    float? P50Kw, float? P90Kw, int SampleCount);

public sealed record AvailabilitySeriesDto(uint CircuitId, IReadOnlyList<AvailabilityPointDto> Points);

public sealed record LiveForecastDto(string Profile, long SimTimeSeconds, int SampleIntervalSeconds,
    int HorizonSeconds, int HistoryWindowSeconds, IReadOnlyList<AvailabilitySeriesDto> Series);

public sealed record CapacitySettlementStatusDto(bool Enabled, decimal PriceUsdPerMwDay,
    decimal ShortfallUsdPerKw, decimal CustomerSharePercent, int SettledEvents, string? Product = null,
    int AccessFees = 0, decimal EmergencyShortfallUsdPerKwh = 0)
{
    /// <summary>Access fees are settled like calls, but are not calls.</summary>
    public int CallsPaid => SettledEvents - AccessFees;
}

public sealed record IngestStatsDto(long Batches, long Readings, IReadOnlyList<CircuitStatsDto> Circuits);

public sealed record CircuitStatsDto(uint CircuitId, long Batches, ulong LastSequence, long LastSimTimeSeconds);

public sealed record PublishStatsDto(long Batches, ulong LastSequence);
public sealed record PublishLagDto(int PendingMessages, double OldestPendingSeconds,
    double LastAcknowledgementSeconds, double MaximumAcknowledgementSeconds);

public sealed record LedgerEntryDto(
    uint DeviceId, string Service, long IntervalStartSeconds, uint IntervalDurationSeconds,
    decimal CustomerShareUsd, decimal VppShareUsd)
{
    public decimal TotalUsd => CustomerShareUsd + VppShareUsd;
}

public sealed record HistoricalReadingDto(
    uint DeviceId, uint CircuitId, long SimTimeSeconds, float PowerKw, float StateOfChargeFraction);

public sealed record HistoryRangeDto(long FirstSimTimeSeconds, long LastSimTimeSeconds);

public sealed record SimControlStatusDto(bool Paused, bool CommsOutage, double SpeedMultiplier,
    bool HeatSpikeSupported = false, bool HeatSpikePending = false, long HeatSpikeEndSeconds = -1,
    LiveWeatherStatusDto? Weather = null, long CompletedAtSeconds = -1,
    DateTime? LocalStart = null, SkyStatusDto? Sky = null, bool WaitingForVpp = false,
    int HomesWithoutPower = 0)
{
    /// <summary>The scenario reached its duration: the run cannot advance and accepts no commands.</summary>
    public bool Completed => CompletedAtSeconds >= 0;
}

/// <summary>
/// The clouds now. Percentages are of full sun across the city's homes, and <see cref="Field"/> is a
/// base64 square of sunlight over the whole map, 0-255. Null when a run has no sky to control.
/// </summary>
public sealed record SkyStatusDto(string Kind, int LowPercent, int HighPercent, int AveragePercent, int Columns, string Field)
{
    public string Name => Kind switch
    {
        "Clear" => "Clear sky",
        "ThinCloud" => "Thin cloud",
        "BrokenCloud" => "Broken cloud",
        "OvercastLow" => "Overcast, low",
        "OvercastMedium" => "Overcast, medium",
        "OvercastHigh" => "Overcast, high",
        _ => Kind,
    };
}

public sealed record LiveWeatherStatusDto(long SimTimeSeconds, float? OutdoorC, float? IrradianceWPerM2,
    long EndSeconds, float DeltaC, float SolarMultiplier);

public sealed record HomeMapRowDto(uint HomeId, uint CircuitId, float? NetLoadKw, bool Measured,
    bool Eligible, bool UnderDispatch, bool CircuitConstrained, float? LiveKw = null, float? MapX = null, float? MapY = null);

public sealed record PowerMixRowDto(string Kind, double DrawKw, double SupplyKw, int Devices, int Reporting,
    double VppSupplyKw = 0, int UnderDispatch = 0, int Enrolled = 0, double VppDrawKw = 0, int Held = 0);

/// <summary>One segment of a power gauge.</summary>
public sealed record PowerSlice(string Kind, string Name, double Kw);

public sealed record PowerMixDto(long SimTimeSeconds, IReadOnlyList<PowerMixRowDto> Kinds,
    double EnrolledStoredKwh = 0, double EnrolledCapacityKwh = 0, IReadOnlyList<uint>? ConstrainedCircuits = null);

public sealed record HomeMapResponseDto(long SimTimeSeconds, IReadOnlyList<HomeMapRowDto> Homes);

public sealed record HomeDeviceDetailDto(uint DeviceId, string Kind, bool Enrolled, float MaxChargeKw,
    float MaxDischargeKw, double CapacityKwh, DeviceSnapshotDto? Reading, IReadOnlyList<string> EligibilityReasons);

public sealed record HomeDetailDto(long SimTimeSeconds, uint TransformerId, uint SubstationId,
    HomeMapRowDto Home, long? MeterEndSeconds, IReadOnlyList<HomeDeviceDetailDto> Devices);
