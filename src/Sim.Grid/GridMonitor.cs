using Sim.Core.Engine;

namespace Sim.Grid;

/// <summary>An asset's latest loading and accumulated overload time.</summary>
/// <param name="LoadingFraction">The magnitude of net kW divided by rated kW.</param>
/// <param name="OverloadSeconds">Cumulative simulated seconds spent above the rating.</param>
/// <param name="Overloaded">Whether the last interval exceeded the rating.</param>
public readonly record struct GridLoading(float LoadingFraction, long OverloadSeconds, bool Overloaded)
{
    /// <summary>Loading expressed as a percent of the rating.</summary>
    public double LoadingPercent => LoadingFraction * 100d;

    /// <summary>Cumulative overload duration in minutes.</summary>
    public double OverloadMinutes => OverloadSeconds / 60d;
}

/// <summary>A circuit entering or leaving overload after one completed step.</summary>
/// <param name="CircuitId">The one-based circuit ID.</param>
/// <param name="SimTimeSeconds">The end of the completed step.</param>
/// <param name="Loading">The circuit readings after accounting for that interval.</param>
public readonly record struct GridTransition(uint CircuitId, long SimTimeSeconds, GridLoading Loading);

/// <summary>Tracks loading and transition events for a single simulation run.</summary>
public sealed partial class GridMonitor : IGridObserver
{
    private readonly GridRatings _ratings;
    private readonly GridLoading[] _transformers;
    private readonly GridLoading[] _circuits;
    private readonly GridLoading[] _substations;
    private readonly GridTransition[] _transitions;
    private long? _lastStepEnd;
    private int _transitionCount;

    /// <summary>Initializes an unloaded and unconstrained grid.</summary>
    /// <param name="ratings">Ratings in the order the engine supplies them.</param>
    public GridMonitor(GridRatings ratings)
    {
        ArgumentNullException.ThrowIfNull(ratings);
        _ratings = ratings;
        _transformers = new GridLoading[ratings.Transformers.Length];
        _circuits = new GridLoading[ratings.Circuits.Length];
        _substations = new GridLoading[ratings.Substations.Length];
        _transitions = new GridTransition[_circuits.Length];
    }

    /// <summary>Current transformer loading in city order.</summary>
    public ReadOnlySpan<GridLoading> Transformers => _transformers;

    /// <summary>Current circuit loading in city order.</summary>
    public ReadOnlySpan<GridLoading> Circuits => _circuits;

    /// <summary>Current substation loading in city order.</summary>
    public ReadOnlySpan<GridLoading> Substations => _substations;

    /// <summary>The previous completed step's circuit changes, ordered by circuit ID.</summary>
    public ReadOnlySpan<GridTransition> Transitions => _transitions.AsSpan(0, _transitionCount);

    /// <inheritdoc />
    public void Observe(
        long stepEndSeconds, int stepSeconds,
        ReadOnlySpan<double> transformerKw, ReadOnlySpan<double> circuitKw, ReadOnlySpan<double> substationKw)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);
        long stepStart = checked(stepEndSeconds - stepSeconds);
        if (_lastStepEnd is long previous && stepStart != previous)
        {
            throw new ArgumentException("Grid observations must cover consecutive simulation steps.", nameof(stepEndSeconds));
        }

        ValidateLoads(transformerKw, _ratings.Transformers, nameof(transformerKw));
        ValidateLoads(circuitKw, _ratings.Circuits, nameof(circuitKw));
        ValidateLoads(substationKw, _ratings.Substations, nameof(substationKw));

        Track(transformerKw, _ratings.Transformers, _transformers, stepSeconds);
        Track(substationKw, _ratings.Substations, _substations, stepSeconds);
        _transitionCount = 0;
        for (int circuit = 0; circuit < _circuits.Length; circuit++)
        {
            GridLoading old = _circuits[circuit];
            GridLoading next = Sample(circuitKw[circuit], _ratings.Circuits[circuit], old, stepSeconds);
            _circuits[circuit] = next;
            if (old.Overloaded != next.Overloaded)
            {
                _transitions[_transitionCount++] = new GridTransition((uint)(circuit + 1), stepEndSeconds, next);
            }
        }

        _lastStepEnd = stepEndSeconds;
    }

    private static void ValidateLoads(ReadOnlySpan<double> loads, ReadOnlySpan<float> ratings, string parameter)
    {
        if (loads.Length != ratings.Length)
        {
            throw new ArgumentException("The number of grid loads differs from the number of ratings.", parameter);
        }

        for (int i = 0; i < loads.Length; i++)
        {
            double absoluteKw = Math.Abs(loads[i]);
            if (!(absoluteKw <= ratings[i] * (double)float.MaxValue))
            {
                throw new ArgumentException("Grid loading must be finite and representable.", parameter);
            }
        }
    }

    private static void Track(ReadOnlySpan<double> loads, ReadOnlySpan<float> ratings, GridLoading[] state, int stepSeconds)
    {
        for (int i = 0; i < loads.Length; i++)
        {
            state[i] = Sample(loads[i], ratings[i], state[i], stepSeconds);
        }
    }

    private static GridLoading Sample(double kw, float rating, GridLoading previous, int stepSeconds)
    {
        double magnitudeKw = Math.Abs(kw);
        bool overloaded = magnitudeKw > rating;
        long seconds = previous.OverloadSeconds + (overloaded ? stepSeconds : 0);
        return new GridLoading((float)(magnitudeKw / rating), seconds, overloaded);
    }
}
