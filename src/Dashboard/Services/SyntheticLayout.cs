namespace Dashboard.Services;

/// <summary>
/// PLAN-phase2.md 4's "WebGL map... of every home." Positions every device deterministically by
/// its circuit and its rank within that circuit - a grid of circuits, each holding a smaller
/// grid of its own devices - never real geographic coordinates. Decision 0069: nothing in this
/// solution has ever recorded a home's latitude and longitude (checked directly, not assumed -
/// neither the synthetic city builder nor the real Spokane one carries any), so a point here is
/// "this device, on this circuit," not "this address." A basemap library (MapLibre, deck.gl)
/// would need real coordinates to mean anything; drawing synthetic positions on top of one would
/// look like real Spokane geography while being invented, which is exactly the kind of
/// fabrication this project has refused everywhere else (decisions 0057, 0061, 0064). Plain
/// WebGL2 draws the same colored points without that risk.
/// </summary>
public sealed class SyntheticLayout
{
    /// <summary>
    /// A point in [0, 1] x [0, 1] - the caller scales to its own canvas. Deterministic: the same
    /// (circuitId, deviceId, circuitCount, deviceCountInCircuit, deviceRankInCircuit) always
    /// produces the same point, so a point's position never jitters between ticks.
    /// </summary>
    public (float X, float Y) PositionOf(
        uint circuitId, int circuitRank, int circuitCount, int deviceRankInCircuit, int deviceCountInCircuit)
    {
        if (circuitCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(circuitCount), circuitCount, "Must be positive.");
        }

        if (deviceCountInCircuit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deviceCountInCircuit), deviceCountInCircuit, "Must be positive.");
        }

        int gridSide = (int)Math.Ceiling(Math.Sqrt(circuitCount));
        int circuitCol = circuitRank % gridSide;
        int circuitRow = circuitRank / gridSide;
        float cellWidth = 1f / gridSide;
        float cellHeight = 1f / gridSide;

        int deviceGridSide = (int)Math.Ceiling(Math.Sqrt(deviceCountInCircuit));
        int deviceCol = deviceRankInCircuit % deviceGridSide;
        int deviceRow = deviceRankInCircuit / deviceGridSide;

        // A small inset so a circuit's own devices never touch the edge of its cell, which is
        // what would otherwise make adjacent circuits' points appear to merge.
        const float Inset = 0.1f;
        float usableWidth = cellWidth * (1f - (2 * Inset));
        float usableHeight = cellHeight * (1f - (2 * Inset));
        float deviceStepX = deviceGridSide > 1 ? usableWidth / (deviceGridSide - 1) : 0f;
        float deviceStepY = deviceGridSide > 1 ? usableHeight / (deviceGridSide - 1) : 0f;

        float x = (circuitCol * cellWidth) + (cellWidth * Inset) + (deviceCol * deviceStepX);
        float y = (circuitRow * cellHeight) + (cellHeight * Inset) + (deviceRow * deviceStepY);

        // circuitId is not used for position (rank is - a stable, gapless index), but every
        // signature in this class names it anyway so a caller never has to pass just a rank and
        // wonder which device that rank belongs to.
        _ = circuitId;
        return (x, y);
    }
}
