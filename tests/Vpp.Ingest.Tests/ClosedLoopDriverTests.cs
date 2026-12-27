using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Vpp.Dispatch;
using Vpp.Fleet;
using Vpp.Ingest;
using Vpp.Pooling;
using Vpp.Rules;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Ingest.Tests;

/// <summary>
/// <c>ClosedLoopDriver</c> against an empty fleet (nothing is ever eligible on any circuit), so
/// every firing takes the "no eligible device" refusal path inside
/// <c>DispatchPublisherService.DispatchToPoolAsync</c> without ever touching the MQTT client -
/// that path never awaits the connection, so a <c>DispatchPublisherService</c> that was
/// constructed but never started (no real broker) is enough to exercise the driver's own firing
/// logic for real, deterministically, with no broker at all. The successful-dispatch path is
/// covered against a real broker in <c>Integration.Tests</c> instead.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ClosedLoopDriverTests
{
    private static (ClosedLoopDriver Driver, DispatchPublisherService Dispatch) BuildDriver(
        DispatchSchedule schedule, RulesProfile? profile = null)
    {
        profile ??= RulesProfile.RtoBaaja2108;
        DeviceRegistry registry = new(); // empty: nothing is ever eligible
        FleetState fleet = new(registry);
        CircuitConstraintTracker constraints = new();
        EventHistory history = new();
        Dispatcher dispatcher = new(registry, fleet, history, constraints);
        DispatchPublisherService dispatch = new(
            NullLogger<DispatchPublisherService>.Instance, new ConfigurationBuilder().Build(), dispatcher);
        PoolingEngine poolingEngine = new(registry, fleet, constraints);
        MarketCandidates candidates = new(registry, fleet, history, poolingEngine, constraints,
            new HomeMapState(), new ClockTracker(), profile);

        ClosedLoopDriver driver = new(
            NullLogger<ClosedLoopDriver>.Instance, schedule, dispatch, poolingEngine, profile, candidates);
        return (driver, dispatch);
    }

    private static async Task<IReadOnlyList<ClosedLoopFiring>> HistoryEventually(
        ClosedLoopDriver driver, int expectedCount)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        while (!deadline.IsCancellationRequested)
        {
            IReadOnlyList<ClosedLoopFiring> history = driver.History;
            if (history.Count >= expectedCount)
            {
                return history;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), CancellationToken.None);
        }

        throw new TimeoutException($"History never reached {expectedCount} entries.");
    }

    [Fact]
    public void Live_awards_are_idempotent_future_aligned_profile_compatible_and_nonoverlapping()
    {
        (ClosedLoopDriver driver, DispatchPublisherService dispatch) = BuildDriver(new DispatchSchedule([]));
        using (dispatch)
        {
            DispatchScheduleEntry call = new(1, 600, 40, 300, new("Capacity", 1, 50, 300));
            driver.TrySchedule(call, 300).ShouldBeTrue();
            driver.TrySchedule(call, 700).ShouldBeTrue();
            driver.TrySchedule(call with { TargetKw = 41 }, 300).ShouldBeFalse();
            driver.TrySchedule(call with { CircuitId = 2, TargetKw = 60 }, 300).ShouldBeFalse();
            driver.TrySchedule(call with { CircuitId = 2, TriggerSimTimeSeconds = 601 }, 300).ShouldBeFalse();
            driver.TrySchedule(call with { CircuitId = 2 }, 600).ShouldBeFalse();
            driver.TrySchedule(call with { CircuitId = 2, Market = new("UtilityEvent", 2, 50, 0.5m) }, 300).ShouldBeFalse();
            driver.TrySchedule(call with { CircuitId = 2, Market = new("Reserves", 3, 50, 20) }, 300).ShouldBeFalse();
            driver.Entries.ShouldBe([call]);
            driver.OnClockAdvanced(600);
            driver.OnClockAdvanced(601);
            driver.History.Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task An_entry_fires_once_its_trigger_time_is_reached()
    {
        (ClosedLoopDriver driver, DispatchPublisherService dispatch) =
            BuildDriver(new DispatchSchedule([new DispatchScheduleEntry(1, 100, 5f, 60)]));
        using (dispatch)
        {
            driver.OnClockAdvanced(100);

            IReadOnlyList<ClosedLoopFiring> history = await HistoryEventually(driver, 1);
            history.Single().Entry.CircuitId.ShouldBe(1u);
            history.Single().Attempt.Attempted.ShouldBeFalse("no device was ever registered");
            history.Single().Attempt.RefusalReason.ShouldBe("NoEligibleDeviceOnCircuit");
        }
    }

    /// <summary>Utility events and day-ahead calls draw on the market candidates, not on the circuit's pool,
    /// so an empty fleet refuses them for a different reason than the plain entry above.</summary>
    [Theory]
    [InlineData(LedgerServices.UtilityEvent, nameof(RulesProfile.SpokaneToday))]
    [InlineData(LedgerServices.DayAheadEnergy, nameof(RulesProfile.RtoBaaja2108))]
    public async Task A_call_for_metered_energy_is_refused_when_no_market_candidate_is_eligible(string product, string profileName)
    {
        DispatchScheduleEntry entry = new(1, 100, 5f, 60, new(product, 1, 5f, 1m));
        (ClosedLoopDriver driver, DispatchPublisherService dispatch) = BuildDriver(
            new DispatchSchedule([entry]), RulesProfile.All.Single(profile => profile.Name == profileName));
        using (dispatch)
        {
            driver.OnClockAdvanced(100);

            ClosedLoopFiring firing = (await HistoryEventually(driver, 1)).Single();
            firing.Entry.ShouldBe(entry);
            firing.Attempt.Attempted.ShouldBeFalse();
            firing.Attempt.RefusalReason.ShouldBe("NoEligibleMarketDevices");
        }
    }

    [Fact]
    public void An_entry_does_not_fire_before_its_trigger_time()
    {
        (ClosedLoopDriver driver, DispatchPublisherService dispatch) =
            BuildDriver(new DispatchSchedule([new DispatchScheduleEntry(1, 100, 5f, 60)]));
        using (dispatch)
        {
            driver.OnClockAdvanced(99);

            driver.History.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Each_entry_fires_exactly_once_even_across_many_clock_advances()
    {
        (ClosedLoopDriver driver, DispatchPublisherService dispatch) =
            BuildDriver(new DispatchSchedule([new DispatchScheduleEntry(1, 100, 5f, 60)]));
        using (dispatch)
        {
            driver.OnClockAdvanced(100);
            await HistoryEventually(driver, 1);
            driver.OnClockAdvanced(200);
            driver.OnClockAdvanced(300);

            // Give any (wrongly) repeated firing a chance to land before asserting it did not.
            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
            driver.History.Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task A_comms_outage_catch_up_fires_every_overdue_entry_in_order_on_the_next_tick()
    {
        DispatchSchedule schedule = new(
        [
            new DispatchScheduleEntry(1, 100, 5f, 60),
            new DispatchScheduleEntry(2, 200, 6f, 60),
            new DispatchScheduleEntry(3, 900, 7f, 60),
        ]);
        (ClosedLoopDriver driver, DispatchPublisherService dispatch) = BuildDriver(schedule);
        using (dispatch)
        {
            // No ticks at all between startup and 500 - the same shape a comms outage produces.
            driver.OnClockAdvanced(500);

            IReadOnlyList<ClosedLoopFiring> history = await HistoryEventually(driver, 2);
            history.Select(f => f.Entry.CircuitId).ShouldBe<uint>([1, 2]);
        }
    }

    [Fact]
    public async Task Running_the_same_schedule_twice_produces_identical_history()
    {
        DispatchScheduleEntry[] entries =
        [
            new DispatchScheduleEntry(1, 100, 5f, 60),
            new DispatchScheduleEntry(2, 200, 6f, 60),
        ];

        (ClosedLoopDriver first, DispatchPublisherService firstDispatch) = BuildDriver(new DispatchSchedule(entries));
        using (firstDispatch)
        {
            first.OnClockAdvanced(100);
            first.OnClockAdvanced(200);
            IReadOnlyList<ClosedLoopFiring> firstHistory = await HistoryEventually(first, 2);

            (ClosedLoopDriver second, DispatchPublisherService secondDispatch) = BuildDriver(new DispatchSchedule(entries));
            using (secondDispatch)
            {
                second.OnClockAdvanced(100);
                second.OnClockAdvanced(200);
                IReadOnlyList<ClosedLoopFiring> secondHistory = await HistoryEventually(second, 2);

                firstHistory.ShouldBe(secondHistory);
            }
        }
    }
}
