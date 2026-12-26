using System.Collections.Concurrent;
using Contracts.V1;

namespace Vpp.Fleet;

/// <summary>
/// The latest known constrained state per circuit, from <c>sim/{circuit}/constraints</c> -
/// originally decision 0057's "respecting... <c>GridConstraint</c>" for 2.5's pooling, moved
/// here from <c>Vpp.Pooling</c> by decision 0059 once 2.7 needed it too: <see
/// cref="Vpp.Dispatch.EnrollmentValidator"/> must respect a constrained circuit exactly as
/// much as pooling does, and <c>Vpp.Dispatch</c> may not reference <c>Vpp.Pooling</c>. Moving
/// the tracker to the project both already depend on is simpler than inventing a second one.
/// <see cref="GridConstraint"/> is published only on a transition, never while the state
/// persists, so this remembers the last transition per circuit the same way <c>ClockTracker</c>
/// remembers the last clock broadcast.
/// <para>
/// <b>A circuit never reported is not constrained</b>, not unknown: the message is published "when
/// a circuit enters or leaves a constrained state", so a circuit silent since startup has simply
/// never entered one. Defaulting to constrained for silence would exclude every circuit before
/// the first <c>GridConstraint</c> ever arrives, which is not what "no news" means here.
/// </para>
/// <para>
/// Thread-safe: fed from the MQTT client's callback, same concern as every other tracker here.
/// </para>
/// </summary>
public sealed class CircuitConstraintTracker
{
    private readonly ConcurrentDictionary<uint, (bool Constrained, bool RelievedByDischarge)> _constrained = new();

    /// <summary>Records a transition.</summary>
    public void Record(GridConstraint constraint)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        _constrained[constraint.CircuitId] = (constraint.Constrained, constraint.RelievedByDischarge);
    }

    /// <summary>Whether this circuit is currently known to be constrained.</summary>
    public bool IsConstrained(uint circuitId) => _constrained.GetValueOrDefault(circuitId).Constrained;

    /// <summary>
    /// Whether a circuit's state rules out a battery setpoint. Discharging is allowed when homes are drawing too
    /// much, because it helps (decision 0096).
    /// </summary>
    public bool Blocks(uint circuitId, float setpointKw) =>
        _constrained.GetValueOrDefault(circuitId) is { Constrained: true } state
        && !(state.RelievedByDischarge && setpointKw <= 0);
}
