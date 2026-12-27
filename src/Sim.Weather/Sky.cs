using Sim.Core.Engine;
using Sim.Core.Random;

namespace Sim.Weather;

/// <summary>What the clouds are doing.</summary>
public enum SkyKind
{
    /// <summary>Every home gets full sun.</summary>
    Clear,

    /// <summary>An even veil: 85-95% of full sun everywhere, changing slowly.</summary>
    ThinCloud,

    /// <summary>Separate clouds: 0% in a shadow, 100% between them.</summary>
    BrokenCloud,

    /// <summary>Low-severity overcast: 20-45% of full sun.</summary>
    OvercastLow,

    /// <summary>Medium-severity overcast: 10-25% of full sun.</summary>
    OvercastMedium,

    /// <summary>High-severity overcast: 5-10% of full sun.</summary>
    OvercastHigh,
}

/// <summary>A sky that takes over at a simulated second.</summary>
/// <param name="AtSeconds">When the new sky starts to move in.</param>
/// <param name="Kind">The new sky.</param>
public sealed record SkyChange(long AtSeconds, SkyKind Kind);

/// <summary>
/// The share of sunlight reaching each home (decision 0082). It is a pure function of seed, position
/// and time, so results do not depend on the engine, the thread count or where a run was resumed.
/// </summary>
public sealed class Sky : ILocalSunlight
{
    /// <summary>How long one sky takes to give way to the next.</summary>
    public const long TransitionSeconds = 300;

    private const float CloudKm = 1.8f;
    private const float OvercastKm = 4f;
    private const float VeilKm = 15f;
    private const double WindKmPerSecondX = 0.008;
    private const double WindKmPerSecondY = 0.003;

    private readonly ulong _seed;
    private readonly float[] _homeX;
    private readonly float[] _homeY;
    private readonly float _cityKm;
    private volatile SkyChange[] _changes;

    /// <summary>Creates the sky over homes placed on the unit square.</summary>
    /// <param name="seed">The scenario seed.</param>
    /// <param name="homeX">Each home's position across the city, 0 to 1, by home ordinal.</param>
    /// <param name="homeY">Each home's position down the city, 0 to 1, by home ordinal.</param>
    /// <param name="cityKm">The width of the unit square.</param>
    /// <param name="changes">Skies in the scenario. The sky is clear before the first one.</param>
    public Sky(ulong seed, float[] homeX, float[] homeY, float cityKm, IEnumerable<SkyChange>? changes = null)
    {
        ArgumentNullException.ThrowIfNull(homeX);
        ArgumentNullException.ThrowIfNull(homeY);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cityKm);
        if (homeX.Length != homeY.Length)
        {
            throw new ArgumentException("Every home needs both coordinates.", nameof(homeY));
        }

        _seed = seed;
        _homeX = homeX;
        _homeY = homeY;
        _cityKm = cityKm;
        _changes = [.. (changes ?? []).OrderBy(change => change.AtSeconds)];
    }

    /// <summary>Homes under this sky.</summary>
    public int HomeCount => _homeX.Length;

    /// <summary>Adds a change. It holds until the next one already planned.</summary>
    public void Change(SkyChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        // OrderBy is stable, so a later request at the same second wins.
        _changes = [.. _changes.Append(change).OrderBy(item => item.AtSeconds)];
    }

    /// <summary>The sky at this second, or the one moving in.</summary>
    public SkyKind KindAt(long simTimeSeconds)
    {
        SkyChange[] changes = _changes;
        int latest = Latest(changes, simTimeSeconds);
        return latest < 0 ? SkyKind.Clear : changes[latest].Kind;
    }

    /// <inheritdoc />
    public float SunFraction(int home, long simTimeSeconds) => SunFractionAt(_homeX[home], _homeY[home], simTimeSeconds);

    /// <summary>The share of full sun, 0 to 1, at a point on the unit square.</summary>
    public float SunFractionAt(float x, float y, long simTimeSeconds)
    {
        SkyChange[] changes = _changes;
        int latest = Latest(changes, simTimeSeconds);

        // Start from the last sky that has fully arrived, then blend in any still moving in.
        int settled = latest;
        while (settled >= 0 && Arrival(changes[settled], simTimeSeconds) < 1f)
        {
            settled--;
        }

        float sun = settled < 0 ? 1f : Pattern(changes[settled].Kind, x, y, simTimeSeconds);
        for (int index = settled + 1; index <= latest; index++)
        {
            sun += (Pattern(changes[index].Kind, x, y, simTimeSeconds) - sun) * Arrival(changes[index], simTimeSeconds);
        }

        return Math.Clamp(sun, 0f, 1f);
    }

    private static int Latest(SkyChange[] changes, long time)
    {
        int index = changes.Length - 1;
        while (index >= 0 && changes[index].AtSeconds > time)
        {
            index--;
        }

        return index;
    }

    // A sky set for the first second was there all along.
    private static float Arrival(SkyChange change, long time) => change.AtSeconds <= 0
        ? 1f
        : Math.Min(1f, (time - change.AtSeconds) / (float)TransitionSeconds);

    private float Pattern(SkyKind kind, float x, float y, long time) => kind switch
    {
        SkyKind.ThinCloud => 0.85f + (0.1f * Field(x, y, time, VeilKm, 0)),
        SkyKind.BrokenCloud => Edge(((4f * Field(x, y, time, CloudKm, 1)) + (2f * Field(x, y, time, CloudKm / 2, 2))
            + Field(x, y, time, CloudKm / 4, 4)) / 7f),
        SkyKind.OvercastLow => 0.2f + (0.25f * Field(x, y, time, OvercastKm, 3)),
        SkyKind.OvercastMedium => 0.1f + (0.15f * Field(x, y, time, OvercastKm, 3)),
        SkyKind.OvercastHigh => 0.05f + (0.05f * Field(x, y, time, OvercastKm, 3)),
        _ => 1f,
    };

    /// <summary>Turns a smooth field into clouds with soft edges, half of them covering the ground.</summary>
    private static float Edge(float value) => Smooth(Math.Clamp((value - 0.41f) / 0.18f, 0f, 1f));

    /// <summary>Smooth noise from 0 to 1, drifting with the wind.</summary>
    private float Field(float x, float y, long time, float cellKm, int layer)
    {
        double east = ((x * _cityKm) - (WindKmPerSecondX * time)) / cellKm;
        double south = ((y * _cityKm) - (WindKmPerSecondY * time)) / cellKm;

        // The noise is built on squares. Turning each layer its own way keeps clouds from looking square.
        (double cos, double sin) = Turn(layer);
        double across = (east * cos) - (south * sin);
        double down = (east * sin) + (south * cos);
        long column = (long)Math.Floor(across);
        long row = (long)Math.Floor(down);
        float u = Smooth((float)(across - column));
        float v = Smooth((float)(down - row));
        float topLeft = Corner(column, row, layer);
        float bottomLeft = Corner(column, row + 1, layer);
        float top = topLeft + ((Corner(column + 1, row, layer) - topLeft) * u);
        float bottom = bottomLeft + ((Corner(column + 1, row + 1, layer) - bottomLeft) * u);
        return top + ((bottom - top) * v);
    }

    // 3-4-5, 5-12-13 and 8-15-17 triangles: exact enough to need no trigonometry on the hot path.
    private static (double Cos, double Sin) Turn(int layer) => layer switch
    {
        1 => (4.0 / 5, 3.0 / 5),
        2 => (12.0 / 13, -5.0 / 13),
        4 => (8.0 / 17, 15.0 / 17),
        _ => (1, 0),
    };

    private float Corner(long column, long row, int layer) =>
        (float)SimRandom.Uniform(_seed, unchecked((uint)column), DrawPurpose.CloudField, row, layer);

    private static float Smooth(float t) => t * t * (3f - (2f * t));
}
