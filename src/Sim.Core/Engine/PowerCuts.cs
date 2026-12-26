using Sim.Core.Cities;

namespace Sim.Core.Engine;

/// <summary>
/// Cuts power to some neighborhoods when a circuit stays over its limit, and gives it back later (decision 0096).
/// <para>
/// The rules are the ones Avista published for its June 2021 heat wave: a cut lasts about an hour, and nobody is cut
/// again until at least an hour after. A neighborhood is the homes on one transformer. Whole transformers are cut in
/// turn, so the choice never depends on thread count or engine.
/// </para>
/// </summary>
public sealed class PowerCuts
{
    /// <summary>How long a circuit may stay over its limit before anyone is cut.</summary>
    public const int GraceSeconds = 300;

    /// <summary>How long a cut lasts, and the least time before the same homes can be cut again.</summary>
    public const int CutSeconds = 3600;

    /// <summary>The share of the limit a cut brings a circuit back to.</summary>
    public const double TargetShare = 0.95;

    private readonly City _city;
    private readonly float[] _limitKw;
    private readonly int[][] _transformers;
    private readonly int[] _overSeconds;
    private readonly int[] _next;

    // When a transformer gets power back, or 0 while it has power; and when it may be cut again.
    private readonly long[] _restoreAt;
    private readonly long[] _restUntil;

    /// <param name="city">The city whose circuits are watched.</param>
    /// <param name="circuitLimitKw">The most power each circuit may draw.</param>
    public PowerCuts(City city, ReadOnlySpan<float> circuitLimitKw)
    {
        ArgumentNullException.ThrowIfNull(city);
        if (circuitLimitKw.Length != city.CircuitCount)
        {
            throw new ArgumentException("Every circuit needs a limit.", nameof(circuitLimitKw));
        }

        _city = city;
        _limitKw = circuitLimitKw.ToArray();
        int[] circuits = city.TransformerCircuitIndex.ToArray();
        _transformers = [.. Enumerable.Range(0, city.CircuitCount).Select(circuit =>
            Enumerable.Range(0, circuits.Length).Where(transformer => circuits[transformer] == circuit).ToArray())];
        _overSeconds = new int[city.CircuitCount];
        _next = new int[city.CircuitCount];
        _restoreAt = new long[city.TransformerCount];
        _restUntil = new long[city.TransformerCount];
    }

    /// <summary>Homes without power now.</summary>
    public int HomesOut { get; private set; }

    /// <summary>Whether a home is without power.</summary>
    public bool IsOut(int home) => HomesOut > 0 && _restoreAt[_city.HomeTransformerIndex[home]] != 0;

    /// <summary>Restores and cuts neighborhoods at the end of a step. Returns whether any changed.</summary>
    internal bool Update(ReadOnlySpan<double> transformerKw, ReadOnlySpan<double> circuitKw, long now, int stepSeconds)
    {
        bool changed = false;
        for (int transformer = 0; transformer < _restoreAt.Length; transformer++)
        {
            if (_restoreAt[transformer] != 0 && _restoreAt[transformer] <= now)
            {
                _restoreAt[transformer] = 0;
                _restUntil[transformer] = now + CutSeconds;
                HomesOut -= _city.TransformerRanges[transformer].Count;
                changed = true;
            }
        }

        for (int circuit = 0; circuit < _limitKw.Length; circuit++)
        {
            _overSeconds[circuit] = circuitKw[circuit] > _limitKw[circuit] ? _overSeconds[circuit] + stepSeconds : 0;
            if (_overSeconds[circuit] < GraceSeconds)
            {
                continue;
            }

            _overSeconds[circuit] = 0;
            double excess = circuitKw[circuit] - (TargetShare * _limitKw[circuit]);
            int[] line = _transformers[circuit];
            for (int tried = 0; tried < line.Length && excess > 0; tried++)
            {
                int transformer = line[_next[circuit]];
                _next[circuit] = (_next[circuit] + 1) % line.Length;
                if (_restoreAt[transformer] != 0 || _restUntil[transformer] > now || transformerKw[transformer] <= 0)
                {
                    continue;
                }

                _restoreAt[transformer] = now + CutSeconds;
                HomesOut += _city.TransformerRanges[transformer].Count;
                excess -= transformerKw[transformer];
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>Writes who is out, and whose turn is next.</summary>
    public void WriteCheckpoint(BinaryWriter writer)
    {
        CheckpointColumns.Write<int>(writer, _overSeconds);
        CheckpointColumns.Write<int>(writer, _next);
        CheckpointColumns.Write<long>(writer, _restoreAt);
        CheckpointColumns.Write<long>(writer, _restUntil);
    }

    /// <summary>Restores a checkpoint of the same city.</summary>
    public void ReadCheckpoint(BinaryReader reader)
    {
        CheckpointColumns.Read(reader, _overSeconds.AsSpan());
        CheckpointColumns.Read(reader, _next.AsSpan());
        CheckpointColumns.Read(reader, _restoreAt.AsSpan());
        CheckpointColumns.Read(reader, _restUntil.AsSpan());
        HomesOut = 0;
        for (int circuit = 0; circuit < _next.Length; circuit++)
        {
            if (_next[circuit] < 0 || _next[circuit] >= Math.Max(1, _transformers[circuit].Length))
            {
                throw new InvalidDataException("Invalid power cut in checkpoint.");
            }
        }

        for (int transformer = 0; transformer < _restoreAt.Length; transformer++)
        {
            HomesOut += _restoreAt[transformer] != 0 ? _city.TransformerRanges[transformer].Count : 0;
        }
    }
}
