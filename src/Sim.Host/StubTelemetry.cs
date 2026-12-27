using System.Diagnostics;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Logging;
using MQTTnet;

namespace Sim.Host;

/// <summary>
/// The Phase 0.6 telemetry stub: two fake devices, for when no city is configured.
/// <para>
/// The point of the stub is to prove the pipeline end to end: a batch serialized through
/// <see cref="MessageSerializer"/>, published on the topic layout from decision 0005, received by
/// <c>Vpp.Ingest</c>, with one trace spanning publish and receive.
/// </para>
/// </summary>
internal sealed partial class StubTelemetry
{
    /// <summary>The one circuit the stub pretends to simulate.</summary>
    private const uint CircuitId = 1;
    private const float StubBatteryMaxDischargeKw = 5.5f;

    private readonly BrokerConnection _broker;
    private readonly SimControlState _control;
    private readonly ActivitySource _activitySource;
    private readonly Action<TelemetryBatch, Activity?> _recordPublished;
    private readonly ILogger _logger;

    private ulong _sequence;
    private long _simTimeSeconds;

    internal StubTelemetry(BrokerConnection broker, SimControlState control, ActivitySource activitySource,
        Action<TelemetryBatch, Activity?> recordPublished, ILogger logger)
    {
        _broker = broker;
        _control = control;
        _activitySource = activitySource;
        _recordPublished = recordPublished;
        _logger = logger;
    }

    internal async Task PublishAsync(int intervalSeconds, CancellationToken stoppingToken)
    {
        string topic = Topics.Telemetry(CircuitId);
        LogPublishing(topic, intervalSeconds);

        // Decision 0072: the stub's two fake devices were never registered, so Vpp.Fleet's
        // DeviceRegistry stayed permanently empty and every registry-gated view (pooling,
        // eligibility, the dashboard's Fleet/Pools table and most of its map) showed nothing no
        // matter how long the stub ran. Retained, because RegistrySubscriber subscribes after
        // connecting and Aspire does not order that connection ahead of this publish.
        await PublishRegistryAsync(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            // PLAN-phase2.md 4's "pause": the sim's own clock stands still, nothing advances,
            // nothing is checked again until a short wait has passed.
            if (_control.Paused)
            {
                try
                {
                    await Task.Delay(SimControlState.PausePoll, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            using Activity? activity = _activitySource.StartActivity("publish telemetry batch");
            TelemetryBatch batch = NextBatch(intervalSeconds);

            // PLAN-phase2.md 4's "inject a comms outage": sim time keeps advancing - this batch
            // was genuinely computed - but nothing reaches the broker, so nothing reaches
            // Vpp.Ingest either. Decision 0060's closed-loop driver already catches up for free
            // from exactly this shape once a message does arrive again.
            if (!_control.CommsOutage)
            {
                activity?.SetTag("circuit.id", batch.CircuitId);
                activity?.SetTag("batch.sequence", batch.Sequence);
                activity?.SetTag("batch.readings", batch.Readings.Count);

                MqttApplicationMessageBuilder messageBuilder = BrokerConnection.CreateMessage(topic, batch);
                CityRun.AddTraceContext(messageBuilder);

                await _broker.PublishAsync(messageBuilder.Build(), stoppingToken).ConfigureAwait(false);

                _recordPublished(batch, activity);
                LogPublished(batch.Sequence, batch.CircuitId, batch.SimTimeSeconds);
                double speed = _control.SpeedMultiplier;
                ClockState clock = new()
                {
                    RunId = 1,
                    SimTimeSeconds = batch.SimTimeSeconds,
                    Mode = speed == 1 ? ClockMode.RealTime : ClockMode.Scaled,
                    SpeedMultiplier = speed,
                };
                await _broker.PublishAsync(BrokerConnection.CreateMessage(Topics.Clock, clock).Build(), stoppingToken)
                    .ConfigureAwait(false);
            }

            try
            {
                double pacedSeconds = intervalSeconds / _control.SpeedMultiplier;
                await Task.Delay(TimeSpan.FromSeconds(pacedSeconds), stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Registers the stub's two fake devices once, before any telemetry: a facility nothing has a
    /// registry entry for has no eligibility answer at all (decision 0056), not a false one, so
    /// without this the dashboard's Fleet/Pools table and map stay empty regardless of how long
    /// the stub runs or which rules profile is active.
    /// <para>
    /// Device 1 is registered as a real <see cref="DeviceKind.Battery"/> - large enough
    /// (<see cref="StubBatteryMaxDischargeKw"/>) to clear <c>RtoBaaja2108</c>'s own
    /// <c>MinimumFacilityKw</c> (5 kW) - so it can actually become eligible under that profile.
    /// Device 2 is registered honestly as <see cref="DeviceKind.SolarPv"/>, matching what its
    /// reading already represents (decision 0001: it exports); standalone solar can never pass
    /// <c>FacilitySnapshot.DispatchableOnSignal</c> today regardless of profile (decision 0056's
    /// own documented modelling gap), so it is correctly, not accidentally, never eligible. Two
    /// facilities is still below <c>RtoBaaja2108</c>'s <c>MinimumAggregationFacilities</c> (2) once
    /// device 2 is excluded, so the pool that results is real but correctly not poolable - an
    /// honest answer, not a demo number inflated to look busier than two fake devices are.
    /// </para>
    /// </summary>
    private async Task PublishRegistryAsync(CancellationToken stoppingToken)
    {
        var registry = new Registry
        {
            RunId = 1,
            Homes =
            {
                new HomeInfo { HomeId = 1, TransformerId = 1, CircuitId = CircuitId, SubstationId = 1 },
                new HomeInfo { HomeId = 2, TransformerId = 1, CircuitId = CircuitId, SubstationId = 1 },
            },
            Devices =
            {
                new DeviceInfo
                {
                    DeviceId = 1,
                    HomeId = 1,
                    Kind = DeviceKind.Battery,
                    MaxChargeKw = StubBatteryMaxDischargeKw,
                    MaxDischargeKw = StubBatteryMaxDischargeKw,
                    CapacityKwh = 13.5,
                    ReserveFloorFraction = 0.1f,
                    Enrolled = true,
                    MaxEventsPerDay = 0,
                    MaxEventDurationSeconds = 14_400,
                },
                new DeviceInfo
                {
                    DeviceId = 2,
                    HomeId = 2,
                    Kind = DeviceKind.SolarPv,
                    MaxChargeKw = 0f,
                    MaxDischargeKw = 2.25f,
                    CapacityKwh = 0,
                    ReserveFloorFraction = 0f,
                    Enrolled = true,
                    MaxEventsPerDay = 0,
                    MaxEventDurationSeconds = 0,
                },
            },
        };

        MqttApplicationMessage message = BrokerConnection.CreateMessage(Topics.Registry, registry).WithRetainFlag(true).Build();
        await _broker.PublishAsync(message, stoppingToken).ConfigureAwait(false);
    }

    private TelemetryBatch NextBatch(int intervalSeconds)
    {
        _sequence++;
        _simTimeSeconds += intervalSeconds;

        var batch = new TelemetryBatch
        {
            CircuitId = CircuitId,
            Sequence = _sequence,
            SimTimeSeconds = _simTimeSeconds,
        };

        // Two fake devices. Signs follow decision 0001: the battery draws, the PV exports.
        batch.Readings.Add(new DeviceReading
        {
            DeviceId = 1,
            SimTimeSeconds = _simTimeSeconds,
            PowerKw = 3.5f,
            StateOfChargeFraction = 0.6f,
            IsHeartbeat = true,
        });
        batch.Readings.Add(new DeviceReading
        {
            DeviceId = 2,
            SimTimeSeconds = _simTimeSeconds,
            PowerKw = -2.25f,
            IsHeartbeat = true,
        });

        return batch;
    }

    // Source-generated logging: CA1848 is an error under latest-all, and these are on a path that
    // runs every interval.
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Publishing telemetry to {Topic} every {IntervalSeconds}s")]
    private partial void LogPublishing(string topic, int intervalSeconds);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Published batch {Sequence} for circuit {CircuitId} at sim time {SimTimeSeconds}s")]
    private partial void LogPublished(ulong sequence, uint circuitId, long simTimeSeconds);
}
