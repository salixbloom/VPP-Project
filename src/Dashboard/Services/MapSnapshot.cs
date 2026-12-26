namespace Dashboard.Services;

/// <summary>One home's point on the map, for one broadcast tick.</summary>
public sealed record HomePoint(
    uint HomeId, uint CircuitId, float X, float Y, float? NetLoadKw, bool CircuitConstrained, bool Eligible,
    bool UnderDispatch, bool Measured, float? LiveKw = null);

/// <summary>PLAN-phase2.md 4's downsampled map feed - one broadcast tick, every home's point.</summary>
/// <param name="RealGround">Every home stands on a real Spokane plot, so real terrain belongs under them (decision 0094).</param>
public sealed record MapSnapshot(long SimTimeSeconds, IReadOnlyList<HomePoint> Points, bool RealGround = false);

public sealed record MapSelection(uint? CircuitId, uint? HomeId);
