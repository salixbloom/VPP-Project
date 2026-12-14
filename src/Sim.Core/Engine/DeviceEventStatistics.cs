namespace Sim.Core.Engine;

/// <summary>Controller work on the event engine's one-second metering path.</summary>
/// <param name="OccupancyEvaluations">Household occupancy decisions processed.</param>
/// <param name="ThermalEvaluations">Thermostat equipment decisions recomputed.</param>
/// <param name="EvEvaluations">EV session power decisions recomputed.</param>
/// <param name="UnconstrainedBatterySteps">Battery updates that avoided a repeated energy-limit calculation.</param>
public readonly record struct DeviceEventStatistics(long OccupancyEvaluations, long ThermalEvaluations,
    long EvEvaluations, long UnconstrainedBatterySteps);
