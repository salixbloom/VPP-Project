using System.Buffers;
using System.Collections.Concurrent;
using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;
using Shouldly;
using Vpp.Dispatch;
using Vpp.Fleet;
using Vpp.Ingest;
using Vpp.Pooling;
using Vpp.Rules;
using Xunit;

namespace Integration.Tests;

/// <summary>A warned-of day against a real broker: what batteries are actually told to do (decision 0096).</summary>
[Trait("Category", "Integration")]
[Collection(MosquittoCollectionDefinition.Name)]
public sealed class GridReliefServiceTests(MosquittoContainer broker)
{
    private const uint Homes = 10;

    [Fact]
    public async Task An_expected_need_charges_then_holds_then_discharges_every_battery()
    {
        await using Day day = await StartAsync(circuit: 41, expected: [0.5f, 0.5f, 2.9f, 0.5f]);

        day.Report(time: 0, charge: 0.5f, loadKw: 0.5f);
        await day.Relief.CheckAsync(0, day.Token);
        // 85% of 3 kW less the 0.5 kW expected leaves 2.05 kW a home.
        (await day.CommandsAsync(1)).ShouldAllBe(command => Math.Abs(command.SetpointKw - 2.05f) < 0.001f);
        day.Driver.Entries.ShouldHaveSingleItem().TriggerSimTimeSeconds.ShouldBe(7200);
        day.Relief.AccessFees.Sum(fee => fee.Devices.Count).ShouldBe((int)Homes);

        day.Report(3600, 1f, 0.5f);
        await day.Relief.CheckAsync(3600, day.Token);
        (await day.CommandsAsync(2)).ShouldAllBe(command => command.SetpointKw == 0f);
        day.Driver.History.ShouldBeEmpty();

        day.Report(7200, 1f, 2.5f);
        await day.Relief.CheckAsync(7200, day.Token);
        DispatchCommand[] called = await day.CommandsAsync(3, atLeast: 1);
        // Batteries the call does not need go on holding.
        called = [.. called.Where(command => command.SetpointKw != 0f)];
        called.ShouldNotBeEmpty();
        called.ShouldAllBe(command => command.SetpointKw < 0f && command.DurationSeconds == 3600);
        // (2.9 - 2.55) kW for ten homes, and the tenth extra that covers battery losses.
        called.Sum(command => -command.SetpointKw).ShouldBe(3.5f * 1.1f, 0.01f);
        day.Driver.History.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task An_unexpected_peak_gets_one_backup_call_and_a_quiet_forecast_gets_no_charging()
    {
        await using Day day = await StartAsync(circuit: 42, expected: [1f]);

        day.Report(0, 0.9f, 1f);
        await day.Relief.CheckAsync(0, day.Token);
        day.Driver.Entries.ShouldBeEmpty();

        day.Report(300, 0.9f, 3f);
        await day.Relief.CheckAsync(300, day.Token);
        DispatchCommand[] called = await day.CommandsAsync(1, atLeast: 1);
        // From the full 30 kW down to 90% of it.
        called.Sum(command => -command.SetpointKw).ShouldBe(3f * 1.1f, 0.01f);
        day.Driver.Entries.ShouldHaveSingleItem().TargetKw.ShouldBe(3f, 0.001f);

        day.Report(600, 0.9f, 3f);
        await day.Relief.CheckAsync(600, day.Token);
        day.Driver.Entries.Count.ShouldBe(1, "a backup call already running is not repeated");
    }

    [Fact]
    public async Task A_backup_call_promises_only_what_the_batteries_still_have()
    {
        await using Day day = await StartAsync(circuit: 43, expected: [1f]);

        // At their reserve they have nothing to give, so there is nothing to promise.
        day.Report(300, 0.2f, 3f);
        await day.Relief.CheckAsync(300, day.Token);
        day.Driver.Entries.ShouldBeEmpty();
        day.Driver.History.ShouldBeEmpty();

        // Half a percent above it, ten 13.5 kWh batteries hold 0.675 kWh: 2.7 kW for 15 minutes, not the 3.3 asked for.
        day.Report(600, 0.205f, 3f);
        await day.Relief.CheckAsync(600, day.Token);
        DispatchCommand[] called = await day.CommandsAsync(1);
        double sentKw = called.Sum(command => -command.SetpointKw);
        sentKw.ShouldBe(2.7, 0.01);
        DispatchScheduleEntry call = day.Driver.Entries.ShouldHaveSingleItem();
        ((double)call.TargetKw).ShouldBe(sentKw / 1.1, 0.01);
        call.Market!.ForecastKw.ShouldBe(call.TargetKw);

        // The last of it is already promised, so the next check has nothing to add.
        day.Report(900, 0.2f, 3f);
        await day.Relief.CheckAsync(900, day.Token);
        day.Driver.Entries.Count.ShouldBe(1);
    }

    private async Task<Day> StartAsync(uint circuit, float[] expected)
    {
        IConfiguration config = broker.Configuration();
        Registry roster = new() { RunId = 1 };
        for (uint home = 1; home <= Homes; home++)
        {
            roster.Homes.Add(new HomeInfo { HomeId = home, CircuitId = circuit });
            roster.Devices.Add(new DeviceInfo
            {
                DeviceId = home,
                HomeId = home,
                Kind = DeviceKind.Battery,
                Enrolled = true,
                MaxChargeKw = 5,
                MaxDischargeKw = 5,
                CapacityKwh = 13.5f,
                ReserveFloorFraction = 0.2f,
            });
            roster.Devices.Add(new DeviceInfo { DeviceId = 100 + home, HomeId = home, Kind = DeviceKind.BaseLoad });
        }

        DeviceRegistry registry = new();
        registry.Load(roster);
        FleetState fleet = new(registry);
        CircuitConstraintTracker constraints = new();
        EventHistory history = new();
        PoolingEngine pooling = new(registry, fleet, constraints);
        ClockTracker clock = new();
        RulesProfile profile = RulesProfile.RtoBaaja2108;
        // Day disposes both services.
#pragma warning disable CA2000
        DispatchPublisherService dispatch = new(NullLogger<DispatchPublisherService>.Instance, config,
            new Dispatcher(registry, fleet, history, constraints));
        ClosedLoopDriver driver = new(NullLogger<ClosedLoopDriver>.Instance, new DispatchSchedule([]), dispatch,
            pooling, profile, new MarketCandidates(registry, fleet, history, pooling, constraints, new HomeMapState(), clock, profile));
        GridReliefService relief = new(NullLogger<GridReliefService>.Instance,
            new GridNotice { Reason = "test", GridKwPerHome = 3, ExpectedKwPerHome = expected },
            registry, fleet, dispatch, driver, new BatteryCallMeter(), clock);
#pragma warning restore CA2000

        ConcurrentQueue<DispatchCommand> received = new();
        IMqttClient listener = new MqttClientFactory().CreateMqttClient();
        listener.ApplicationMessageReceivedAsync += message =>
        {
            received.Enqueue(DispatchCommand.Parser.ParseFrom(message.ApplicationMessage.Payload.ToArray()));
            return Task.CompletedTask;
        };
        CancellationToken ct = TestContext.Current.CancellationToken;
        await listener.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(broker.Host, broker.Port)
            .WithProtocolVersion(MqttProtocolVersion.V500).Build(), ct);
        await listener.SubscribeAsync(Topics.Dispatch(circuit), cancellationToken: ct);
        await dispatch.StartAsync(ct);
        return new Day(relief, driver, fleet, dispatch, listener, received, ct);
    }

    private sealed record Day(GridReliefService Relief, ClosedLoopDriver Driver, FleetState Fleet,
        DispatchPublisherService Dispatch, IMqttClient Listener, ConcurrentQueue<DispatchCommand> Received,
        CancellationToken Token) : IAsyncDisposable
    {
        internal void Report(long time, float charge, float loadKw)
        {
            for (uint home = 1; home <= Homes; home++)
            {
                Fleet.Record(new DeviceReading { DeviceId = home, SimTimeSeconds = time, StateOfChargeFraction = charge });
                Fleet.Record(new DeviceReading { DeviceId = 100 + home, SimTimeSeconds = time, PowerKw = loadKw });
            }
        }

        /// <summary>Takes the commands of one check, which by default reach every battery.</summary>
        internal async Task<DispatchCommand[]> CommandsAsync(int check, int atLeast = (int)Homes)
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            while (Received.Count < atLeast)
            {
                deadline.IsCancellationRequested.ShouldBeFalse($"check {check} sent {Received.Count} of {atLeast} commands");
                await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
            }

            List<DispatchCommand> taken = [];
            while (Received.TryDequeue(out DispatchCommand? command))
            {
                taken.Add(command);
            }

            return [.. taken];
        }

        public async ValueTask DisposeAsync()
        {
            await Dispatch.StopAsync(CancellationToken.None);
            Dispatch.Dispose();
            Relief.Dispose();
            await Listener.DisconnectAsync(cancellationToken: CancellationToken.None);
            Listener.Dispose();
        }
    }
}
