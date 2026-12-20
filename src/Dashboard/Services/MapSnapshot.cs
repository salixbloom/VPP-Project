namespace Dashboard.Services;

/// <summary>One device's point on the map, for one broadcast tick.</summary>
public sealed record HomePoint(
    uint DeviceId, uint CircuitId, float X, float Y, float NetLoadKw, bool CircuitConstrained, bool Eligible);

/// <summary>PLAN-phase2.md 4's downsampled map feed - one broadcast tick, every device's point.</summary>
public sealed record MapSnapshot(long SimTimeSeconds, IReadOnlyList<HomePoint> Points);
