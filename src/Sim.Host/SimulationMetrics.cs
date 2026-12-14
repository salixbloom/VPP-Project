using System.Diagnostics;
using System.Diagnostics.Metrics;
using ServiceDefaults;
using Sim.Core.Engine;

namespace Sim.Host;

/// <summary>Wall-clock performance of city simulation and broker publication.</summary>
internal sealed class SimulationMetrics : IDisposable
{
    private readonly Meter _meter = new(TelemetryNames.SimMeter);
    private readonly Histogram<double> _tickDuration;
    private readonly Counter<long> _homeSteps;
    private readonly Counter<long> _eventsProcessed;
    private readonly Counter<long> _messagesPublished;
    private readonly Histogram<double> _publishLag;

    public SimulationMetrics(PublishLag lag)
    {
        _tickDuration = _meter.CreateHistogram<double>("sim.tick.duration", "s", "Time to compute a simulation tick, excluding publishing");
        _homeSteps = _meter.CreateCounter<long>("sim.home.steps", "{home}", "Household steps completed");
        _eventsProcessed = _meter.CreateCounter<long>("sim.events.processed", "{event}",
            "Occupancy, thermostat and EV decisions evaluated by the event engine");
        _messagesPublished = _meter.CreateCounter<long>("sim.messages.published", "{message}", "City MQTT publications acknowledged");
        _publishLag = _meter.CreateHistogram<double>("sim.publish.lag", "s", "Time from sealing a tick to broker acknowledgement");
        _meter.CreateObservableGauge("sim.publish.pending", () => lag.Snapshot().PendingMessages, "{message}",
            "Sealed messages awaiting broker acknowledgement");
        _meter.CreateObservableGauge("sim.publish.oldest_pending", () => lag.Snapshot().OldestPendingSeconds, "s",
            "Age of the current unacknowledged batch");
    }

    internal void Tick(Action step, ScenarioEngine engine, int homes, EventDrivenEngine? events)
    {
        bool durationEnabled = _tickDuration.Enabled;
        bool eventsEnabled = events is not null && _eventsProcessed.Enabled;
        long priorEvents = eventsEnabled ? Decisions(events!.Statistics) : 0;
        long started = durationEnabled ? Stopwatch.GetTimestamp() : 0;
        step();

        KeyValuePair<string, object?> tag = new("engine", engine == ScenarioEngine.EventDriven ? "eventDriven" : "reference");
        if (durationEnabled)
        {
            _tickDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tag);
        }

        // CityRun includes live device communications, so both engines meter each home per tick.
        _homeSteps.Add(homes, tag);
        if (eventsEnabled)
        {
            _eventsProcessed.Add(Decisions(events!.Statistics) - priorEvents, tag);
        }
    }

    internal void Acknowledged(double seconds)
    {
        _messagesPublished.Add(1);
        _publishLag.Record(seconds);
    }

    public void Dispose() => _meter.Dispose();

    private static long Decisions(DeviceEventStatistics statistics) =>
        statistics.OccupancyEvaluations + statistics.ThermalEvaluations + statistics.EvEvaluations;
}
