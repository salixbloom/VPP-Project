namespace Sim.Core.Engine;

/// <summary>Receives the completed step's signed grid totals after the serial roll-up.</summary>
public interface IGridObserver
{
    /// <summary>Observes the loads over one simulated step.</summary>
    /// <param name="stepEndSeconds">Simulation timestamp at the end of the step.</param>
    /// <param name="stepSeconds">The simulated step duration in seconds.</param>
    /// <param name="transformerKw">Transformer loads in city order.</param>
    /// <param name="circuitKw">Circuit loads in city order.</param>
    /// <param name="substationKw">Substation loads in city order.</param>
    void Observe(
        long stepEndSeconds, int stepSeconds,
        ReadOnlySpan<double> transformerKw, ReadOnlySpan<double> circuitKw, ReadOnlySpan<double> substationKw);
}
