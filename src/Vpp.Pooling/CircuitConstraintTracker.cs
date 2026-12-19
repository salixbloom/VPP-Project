using System.Collections.Concurrent;
using Contracts.V1;

namespace Vpp.Pooling;

/// <summary>
/// The latest known constrained state per circuit, from <c>sim/{circuit}/constraints</c> -
/// <c>PLAN-phase2.md</c> 2.5's "respecting... <c>GridConstraint</c>". <see cref="GridConstraint"/>
/// is published only on a transition, never while the state persists, so this remembers the last
/// transition per circuit the same way <c>ClockTracker</c> remembers the last clock broadcast.
/// <para>
/// <b>A circuit never reported is not constrained</b>, not unknown: the message is published "when
/// a circuit enters or leaves a constrained state", so a circuit silent since startup has simply
/// never entered one. Defaulting to constrained for silence would exclude every circuit from
/// pooling before the first <c>GridConstraint</c> ever arrives, which is not what "no news" means
/// here.
/// </para>
/// <para>
/// Thread-safe: fed from the MQTT client's callback, same concern as every other tracker here.
/// </para>
/// </summary>
public sealed class CircuitConstraintTracker
{
    private readonly ConcurrentDictionary<uint, bool> _constrained = new();

    /// <summary>Records a transition.</summary>
    public void Record(GridConstraint constraint)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        _constrained[constraint.CircuitId] = constraint.Constrained;
    }

    /// <summary>Whether this circuit is currently known to be constrained.</summary>
    public bool IsConstrained(uint circuitId) => _constrained.GetValueOrDefault(circuitId, false);
}
