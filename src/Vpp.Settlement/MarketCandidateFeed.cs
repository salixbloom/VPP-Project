namespace Vpp.Settlement;

// The /market/candidates feeds: Vpp.Ingest writes them and Market.Sim reads them.

/// <summary>What one circuit's eligible batteries can deliver for the requested duration.</summary>
public sealed record MarketCircuitCandidate(uint CircuitId, float AvailableKw, float RatedKw,
    double? MeteredLoadKw, IReadOnlyList<uint> DeviceIds);

/// <summary>Every circuit that can be offered now, and the rules profile it was checked under.</summary>
public sealed record MarketCandidateFeed(string Profile, long SimTimeSeconds, IReadOnlyList<MarketCircuitCandidate> Circuits);
