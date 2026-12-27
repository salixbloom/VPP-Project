namespace Contracts;

/// <summary>
/// The invented positions shared by the dashboard map and the simulator's clouds: a grid of
/// circuits, each holding a grid of its homes. Used when a city has no positions of its own, unlike
/// one placed on real parcels, whose registry carries them (decision 0086). Sharing
/// one layout is what makes a shadow drawn over a home the shadow that dims its panels (decision 0082).
/// These points are never real geography, so they must not be drawn over a real map (decision 0069).
/// </summary>
public static class CityLayout
{
    // A circuit's homes stay clear of the edge of its cell, so adjacent circuits do not merge.
    private const float Inset = 0.1f;

    /// <summary>How many circuits sit side by side.</summary>
    public static int CircuitsAcross(int circuitCount) => (int)Math.Ceiling(Math.Sqrt(circuitCount));

    /// <summary>A point in [0, 1] x [0, 1]. Circuits rank by ID, and homes by ID within their circuit.</summary>
    public static (float X, float Y) PositionOf(int circuitRank, int circuitCount, int rankInCircuit, int countInCircuit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(circuitCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(countInCircuit);
        int across = CircuitsAcross(circuitCount);
        float cell = 1f / across;
        int side = (int)Math.Ceiling(Math.Sqrt(countInCircuit));
        float step = side > 1 ? cell * (1f - (2 * Inset)) / (side - 1) : 0f;
        return ((circuitRank % across * cell) + (cell * Inset) + (rankInCircuit % side * step),
            (circuitRank / across * cell) + (cell * Inset) + (rankInCircuit / side * step));
    }
}
