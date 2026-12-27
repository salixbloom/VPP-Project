using System.Diagnostics.Metrics;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using Shouldly;
using Vpp.Dispatch;
using Vpp.Fleet;
using Vpp.Ingest;
using Vpp.Ingest.Pipeline;
using Vpp.Ingest.Storage;
using Vpp.Pooling;
using Vpp.Rules;
using Vpp.Settlement;
using Xunit;

namespace Integration.Tests;

/// <summary>
/// <c>PLAN-phase2.md</c> 2.8's <c>ClosedLoop</c> category against a real broker: sim → ingest →
/// state → pools → dispatcher → <c>DispatchCommand</c>, with <see cref="ClosedLoopDriver"/>
/// deciding when, not a test calling an HTTP endpoint by hand. The sim side is a synthetic
/// publisher standing in for it (same approach every other Integration test in this solution
/// already uses), scripted per fixed-seed scenario named below - decision 0060.
/// </summary>
[Trait("Category", "ClosedLoop")]
[Trait("Category", "Integration")]
[Collection(MosquittoCollectionDefinition.Name)]
public sealed class ClosedLoopTests
{
    private const uint CircuitId = 5;
    private const uint DeviceId = 1;
    private const uint SolarHomeBatteryId = 2;

    /// <summary>
    /// <c>RtoBaaja2108</c> with its aggregation minimums relaxed to one facility and zero kW.
    /// These tests exercise the closed loop's own scheduling and firing mechanics, which 2.0's
    /// <c>Vpp.Rules.Tests</c> and 2.5's <c>Vpp.Pooling.Tests</c> already cover exhaustively for
    /// every threshold on its own terms - re-deriving "two facilities, 100 kW" here with a second
    /// synthetic device would test the regulatory arithmetic a second time instead of the loop.
    /// <c>SpokaneToday</c> cannot be used instead: it grants no wholesale market access at all,
    /// so nothing is ever eligible under it, by design.
    /// </summary>
    private static readonly RulesProfile Profile =
        RulesProfile.RtoBaaja2108 with { MinimumAggregationFacilities = 1, MinimumAggregationKw = 0.0 };

    private readonly MosquittoContainer _broker;

    public ClosedLoopTests(MosquittoContainer broker) => _broker = broker;

    private sealed class Pipeline : IAsyncDisposable
    {
        public required ClockTracker Clock { get; init; }
        public required DeviceRegistry Registry { get; init; }
        public required FleetState Fleet { get; init; }
        public required CircuitConstraintTracker Constraints { get; init; }
        public required ClosedLoopDriver Driver { get; init; }
        public required IHostedService[] Services { get; init; }
        public required Meter Meter { get; init; }

        public async ValueTask DisposeAsync()
        {
            foreach (IHostedService service in Services)
            {
                await service.StopAsync(CancellationToken.None);
            }

            foreach (IHostedService service in Services)
            {
                (service as IDisposable)?.Dispose();
            }

            Meter.Dispose();
        }
    }

    private async Task<Pipeline> StartPipelineAsync(
        DispatchSchedule schedule, CancellationToken ct, RulesProfile? rules = null)
    {
        RulesProfile profile = rules ?? Profile;
        IConfiguration config = _broker.Configuration();

        DeviceRegistry registry = new();
        ClockTracker clock = new();
        FleetState fleet = new(registry);
        CircuitConstraintTracker constraints = new();
        EventHistory history = new();
        Dispatcher dispatcher = new(registry, fleet, history, constraints);
        PoolingEngine poolingEngine = new(registry, fleet, constraints);
        MarketCandidates candidates = new(registry, fleet, history, poolingEngine, constraints,
            new HomeMapState(), clock, profile);

        Meter meter = new("closed-loop-test");
        IngestChannel<DeviceReadingRow> channel = new(meter, "test-telemetry");
        IngestState ingestState = new();

        // CA2000 cannot trace ownership through the array below: every one of these is disposed
        // by Pipeline.DisposeAsync, which is this method's actual caller-visible contract.
#pragma warning disable CA2000
        RegistrySubscriber registrySubscriber = new(NullLogger<RegistrySubscriber>.Instance, config, registry);
        ClockSubscriber clockSubscriber = new(NullLogger<ClockSubscriber>.Instance, config, clock);
        ConstraintSubscriber constraintSubscriber = new(NullLogger<ConstraintSubscriber>.Instance, config, constraints);
        TelemetrySubscriber telemetrySubscriber = new(
            NullLogger<TelemetrySubscriber>.Instance, config, ingestState, channel, fleet);
        DispatchPublisherService dispatchService = new(
            NullLogger<DispatchPublisherService>.Instance, config, dispatcher);
#pragma warning restore CA2000

        ClosedLoopDriver driver = new(
            NullLogger<ClosedLoopDriver>.Instance, schedule, dispatchService, poolingEngine, profile, candidates);
        clock.Advanced += driver.OnClockAdvanced;

        IHostedService[] services =
            [registrySubscriber, clockSubscriber, constraintSubscriber, telemetrySubscriber, dispatchService];
        foreach (IHostedService service in services)
        {
            await service.StartAsync(ct);
        }

        return new Pipeline
        {
            Clock = clock,
            Registry = registry,
            Fleet = fleet,
            Constraints = constraints,
            Driver = driver,
            Services = services,
            Meter = meter,
        };
    }

    /// <summary>Registers one enrolled battery on <see cref="CircuitId"/> and waits for both the
    /// registry and a fresh telemetry reading to actually land - the startup race every subscriber
    /// test in this solution has to account for (see CONTINUITY.md's dated entry on it). With
    /// <paramref name="solarHome"/>, a second home on the circuit has the same battery and solar.</summary>
    private static async Task SeedFleetAsync(
        Pipeline pipeline, IMqttClient publisher, CancellationToken ct, bool solarHome = false)
    {
        Registry registry = new()
        {
            Homes = { new HomeInfo { HomeId = 1, CircuitId = CircuitId } },
            Devices = { Battery(DeviceId, homeId: 1) },
        };
        TelemetryBatch batch = new()
        {
            CircuitId = CircuitId,
            Sequence = 1,
            SimTimeSeconds = 0,
            Readings = { new DeviceReading { DeviceId = DeviceId, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f } },
        };
        if (solarHome)
        {
            registry.Homes.Add(new HomeInfo { HomeId = 2, CircuitId = CircuitId });
            registry.Devices.Add(Battery(SolarHomeBatteryId, homeId: 2));
            registry.Devices.Add(new DeviceInfo { DeviceId = 3, HomeId = 2, Kind = DeviceKind.SolarPv });
            batch.Readings.Add(new DeviceReading { DeviceId = SolarHomeBatteryId, SimTimeSeconds = 0, StateOfChargeFraction = 0.8f });
        }

        await Eventually.PublishUntilAsync(
            () => publisher.PublishMessageAsync(Topics.Registry, registry, ct),
            () => registry.Devices.All(device => pipeline.Registry.Find(device.DeviceId) is not null));

        await Eventually.PublishUntilAsync(
            () => publisher.PublishMessageAsync(Topics.Telemetry(CircuitId), batch, ct),
            () => batch.Readings.All(reading => pipeline.Fleet.Snapshot(reading.DeviceId, 0) is not null));
    }

    private static DeviceInfo Battery(uint deviceId, uint homeId) => new()
    {
        DeviceId = deviceId,
        HomeId = homeId,
        Kind = DeviceKind.Battery,
        Enrolled = true,
        MaxChargeKw = 10f,
        MaxDischargeKw = 10f,
    };

    /// <summary>Fixed-seed scenario: a normal day - one enrolled battery, no faults, the scheduled
    /// target is well within its capacity.</summary>
    [Fact]
    public async Task Normal_day_achieves_the_full_scheduled_target()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DispatchSchedule schedule = new([new DispatchScheduleEntry(CircuitId, TriggerSimTimeSeconds: 60, TargetKw: 3f, DurationSeconds: 300)]);

        await using Pipeline pipeline = await StartPipelineAsync(schedule, ct);
        using IMqttClient publisher = await _broker.ConnectClientAsync("closed-loop-normal-day", ct);

        await SeedFleetAsync(pipeline, publisher, ct);

        await Eventually.PublishUntilAsync(
            () => publisher.PublishMessageAsync(Topics.Clock, new ClockState { SimTimeSeconds = 60, Mode = ClockMode.AsFastAsPossible }, ct),
            () => pipeline.Driver.History.Count >= 1);

        ClosedLoopFiring firing = pipeline.Driver.History.Single();
        firing.Entry.CircuitId.ShouldBe(CircuitId);
        firing.Attempt.Attempted.ShouldBeTrue();
        firing.Attempt.Result!.Value.AchievedKw.ShouldBe(3f);
    }

    /// <summary>A utility event dispatches the utility's own candidates. Under this profile no pool is ever
    /// eligible, so going through the pool would refuse the call.</summary>
    [Fact]
    public async Task Utility_event_dispatches_market_candidates_without_an_eligible_pool()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DispatchSchedule schedule = new([new DispatchScheduleEntry(CircuitId, TriggerSimTimeSeconds: 60, TargetKw: 3f,
            DurationSeconds: 300, new MarketCallTerms(LedgerServices.UtilityEvent, 1, 3f, 0.5m))]);

        await using Pipeline pipeline = await StartPipelineAsync(schedule, ct, RulesProfile.SpokaneToday);
        using IMqttClient publisher = await _broker.ConnectClientAsync("closed-loop-utility-event", ct);

        await SeedFleetAsync(pipeline, publisher, ct);

        await Eventually.PublishUntilAsync(
            () => publisher.PublishMessageAsync(Topics.Clock, new ClockState { SimTimeSeconds = 60, Mode = ClockMode.AsFastAsPossible }, ct),
            () => pipeline.Driver.History.Count >= 1);

        ClosedLoopFiring firing = pipeline.Driver.History.Single();
        firing.Attempt.Attempted.ShouldBeTrue();
        firing.Attempt.Result!.Value.AchievedKw.ShouldBe(3f);
    }

    /// <summary>A day-ahead call leaves out homes with solar, whose batteries the circuit's pool includes. The
    /// target needs both batteries, so going through the pool would dispatch both.</summary>
    [Fact]
    public async Task Day_ahead_call_dispatches_market_candidates_and_leaves_out_solar_homes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DispatchSchedule schedule = new([new DispatchScheduleEntry(CircuitId, TriggerSimTimeSeconds: 60, TargetKw: 15f,
            DurationSeconds: 3600, new MarketCallTerms(LedgerServices.DayAheadEnergy, 1, 15f, 80m))]);

        await using Pipeline pipeline = await StartPipelineAsync(schedule, ct);
        using IMqttClient publisher = await _broker.ConnectClientAsync("closed-loop-day-ahead", ct);

        await SeedFleetAsync(pipeline, publisher, ct, solarHome: true);

        await Eventually.PublishUntilAsync(
            () => publisher.PublishMessageAsync(Topics.Clock, new ClockState { SimTimeSeconds = 60, Mode = ClockMode.AsFastAsPossible }, ct),
            () => pipeline.Driver.History.Count >= 1);

        ClosedLoopFiring firing = pipeline.Driver.History.Single();
        firing.Attempt.Attempted.ShouldBeTrue();
        firing.Attempt.Result!.Value.Outcomes.Select(outcome => outcome.DeviceId).ShouldBe([DeviceId]);
    }

    /// <summary>Fixed-seed scenario: a peak event - the circuit is under a utility constraint
    /// exactly when the schedule fires, so the whole pool is refused rather than worsening it
    /// (decision 0059).</summary>
    [Fact]
    public async Task Peak_event_refuses_the_constrained_circuit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DispatchSchedule schedule = new([new DispatchScheduleEntry(CircuitId, TriggerSimTimeSeconds: 60, TargetKw: 3f, DurationSeconds: 300)]);

        await using Pipeline pipeline = await StartPipelineAsync(schedule, ct);
        using IMqttClient publisher = await _broker.ConnectClientAsync("closed-loop-peak-event", ct);

        await SeedFleetAsync(pipeline, publisher, ct);

        await Eventually.PublishUntilAsync(
            () => publisher.PublishMessageAsync(
                Topics.Constraints(CircuitId),
                new GridConstraint { CircuitId = CircuitId, Constrained = true, LoadingFraction = 1.1f }, ct),
            () => pipeline.Constraints.IsConstrained(CircuitId));

        await Eventually.PublishUntilAsync(
            () => publisher.PublishMessageAsync(Topics.Clock, new ClockState { SimTimeSeconds = 60, Mode = ClockMode.AsFastAsPossible }, ct),
            () => pipeline.Driver.History.Count >= 1);

        ClosedLoopFiring firing = pipeline.Driver.History.Single();
        firing.Attempt.Attempted.ShouldBeFalse();
        firing.Attempt.RefusalReason.ShouldBe("CircuitConstrained");
    }

    /// <summary>Fixed-seed scenario: a comms outage mid-event - no clock broadcasts arrive for a
    /// stretch spanning a second scheduled entry's trigger time, so both fire together, in order,
    /// on the next broadcast once connectivity resumes. The driver's own catch-up logic is unit
    /// tested in isolation (<c>Vpp.Ingest.Tests</c>); this proves the real
    /// <c>ClockSubscriber</c> → <c>ClockTracker</c> → driver chain exhibits the same behaviour.</summary>
    [Fact]
    public async Task Comms_outage_mid_event_fires_every_overdue_entry_once_connectivity_resumes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DispatchSchedule schedule = new(
        [
            new DispatchScheduleEntry(CircuitId, TriggerSimTimeSeconds: 60, TargetKw: 2f, DurationSeconds: 300),
            new DispatchScheduleEntry(CircuitId, TriggerSimTimeSeconds: 120, TargetKw: 2f, DurationSeconds: 300),
        ]);

        await using Pipeline pipeline = await StartPipelineAsync(schedule, ct);
        using IMqttClient publisher = await _broker.ConnectClientAsync("closed-loop-comms-outage", ct);

        await SeedFleetAsync(pipeline, publisher, ct);

        // No broadcast at 60 or anywhere in between - the outage. The first tick the subscriber
        // ever sees is already past both trigger times.
        await Eventually.PublishUntilAsync(
            () => publisher.PublishMessageAsync(Topics.Clock, new ClockState { SimTimeSeconds = 200, Mode = ClockMode.AsFastAsPossible }, ct),
            () => pipeline.Driver.History.Count >= 2);

        IReadOnlyList<ClosedLoopFiring> history = pipeline.Driver.History;
        history.Count.ShouldBe(2);
        history[0].Entry.TriggerSimTimeSeconds.ShouldBe(60L);
        history[1].Entry.TriggerSimTimeSeconds.ShouldBe(120L);
        history.ShouldAllBe(f => f.Attempt.Attempted);
    }
}
