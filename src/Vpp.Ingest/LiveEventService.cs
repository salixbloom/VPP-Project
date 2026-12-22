using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Vpp.Dispatch;
using Vpp.Fleet;
using Vpp.Ingest.Storage;
using Vpp.Rules;

namespace Vpp.Ingest;

internal sealed record LiveEventResponse(uint CircuitId, long TriggerSimTimeSeconds, float TargetKw,
    uint DurationSeconds, string Status, string? RefusalReason, float? AllocatedKw, float? AcceptedKw,
    int IssuedCount, int AcknowledgedCount, int ExpectedHomes, int MeteredHomes,
    decimal? MeasuredKwh, decimal? MeasuredKw, MarketCallTerms? Market = null);

internal sealed record SettlementEvent(uint CircuitId, long TriggerSimTimeSeconds, uint DurationSeconds,
    IReadOnlyList<EventDeviceDelivery> Devices, MarketCallTerms? Market = null, float TargetKw = 0);

internal sealed record LiveEventFeed(string Profile, long SimTimeSeconds, IReadOnlyList<LiveEventResponse> Events);
internal sealed record SettlementEventFeed(string Profile, IReadOnlyList<SettlementEvent> Events);

internal sealed class LiveEventService(IServiceProvider services, DeviceRegistry registry,
    ClockTracker clock, EventHistory history, IEventMeterReader meters, RulesProfile profile)
{
    private readonly ConcurrentDictionary<(uint Circuit, long Start), EventDeliveryResult> _completed = new();

    internal async Task<LiveEventFeed> ReadAsync(CancellationToken ct)
    {
        ClosedLoopDriver? driver = services.GetService<ClosedLoopDriver>();
        long now = clock.SimTimeSeconds;
        if (driver is null)
        {
            return new(profile.Name, now, []);
        }

        IReadOnlyList<ClosedLoopFiring> fired = driver.History;
        List<LiveEventResponse> rows = [];
        foreach (DispatchScheduleEntry entry in driver.Entries)
        {
            ClosedLoopFiring? firing = fired.FirstOrDefault(item => item.Entry == entry);
            if (firing is null)
            {
                rows.Add(new(entry.CircuitId, entry.TriggerSimTimeSeconds, entry.TargetKw, entry.DurationSeconds,
                    now < entry.TriggerSimTimeSeconds ? "Scheduled" : "Issuing", null, null, null, 0, 0, 0, 0, null, null, entry.Market));
                continue;
            }

            ClosedLoopFiringResponse dispatch = ClosedLoopFiringResponse.From(firing, history);
            bool overlaps = EventDelivery.HasOverlap(entry, driver.Entries);
            EventDeliveryResult? delivery = overlaps ? null : await ReadDeliveryAsync(firing, fired, now, ct).ConfigureAwait(false);
            string status = dispatch.RefusalReason == "DispatchFailed" ? "Failed"
                : !dispatch.Attempted ? "Refused"
                : dispatch.IssuedCount == 0 ? "No devices dispatched"
                : now < entry.TriggerSimTimeSeconds + entry.DurationSeconds ? "Active"
                : overlaps ? "Overlapping event"
                : !EventDelivery.IsMeterAligned(entry) ? "No aligned baseline"
                : delivery?.MeasuredKwh is not null ? "Measured" : "Awaiting meter coverage";
            rows.Add(new(entry.CircuitId, entry.TriggerSimTimeSeconds, entry.TargetKw, entry.DurationSeconds,
                status, dispatch.RefusalReason, dispatch.AchievedKw, dispatch.AcceptedKw, dispatch.IssuedCount,
                dispatch.AcknowledgedCount, delivery?.ExpectedHomes ?? 0, delivery?.MeteredHomes ?? 0,
                delivery?.MeasuredKwh, delivery?.MeasuredKwh * 3600m / entry.DurationSeconds, entry.Market));
        }

        return new(profile.Name, now, rows);
    }

    internal async Task<SettlementEventFeed> ReadSettlementAsync(CancellationToken ct)
    {
        if (services.GetService<ClosedLoopDriver>() is not { } driver)
        {
            return new(profile.Name, []);
        }

        IReadOnlyList<ClosedLoopFiring> fired = driver.History;
        List<SettlementEvent> result = [];
        foreach (ClosedLoopFiring firing in fired)
        {
            if (!profile.WholesaleMarketAccess && firing.Entry.Market?.Product != "UtilityEvent")
            {
                continue;
            }

            if (EventDelivery.HasOverlap(firing.Entry, driver.Entries))
            {
                continue;
            }

            EventDeliveryResult? delivery = await ReadDeliveryAsync(firing, fired, clock.SimTimeSeconds, ct).ConfigureAwait(false);
            if (delivery?.MeasuredKwh is not null)
            {
                result.Add(new(firing.Entry.CircuitId, firing.Entry.TriggerSimTimeSeconds,
                    firing.Entry.DurationSeconds, delivery.Devices, firing.Entry.Market, firing.Entry.TargetKw));
            }
            else if (firing.Entry.Market is { } market && market.Product != "UtilityEvent"
                && clock.SimTimeSeconds >= firing.Entry.TriggerSimTimeSeconds + firing.Entry.DurationSeconds
                && (firing.Attempt.Result is not { } attempt || attempt.Outcomes.All(outcome => outcome.Command is null)))
            {
                result.Add(new(firing.Entry.CircuitId, firing.Entry.TriggerSimTimeSeconds,
                    firing.Entry.DurationSeconds, [], market, firing.Entry.TargetKw));
            }
        }

        return new(profile.Name, result);
    }

    private async Task<EventDeliveryResult?> ReadDeliveryAsync(ClosedLoopFiring firing,
        IReadOnlyList<ClosedLoopFiring> fired, long now, CancellationToken ct)
    {
        DispatchScheduleEntry entry = firing.Entry;
        if (!EventDelivery.IsMeterAligned(entry) || now < entry.TriggerSimTimeSeconds + entry.DurationSeconds
            || firing.Attempt.Result is not { } dispatch)
        {
            return null;
        }

        var key = (entry.CircuitId, entry.TriggerSimTimeSeconds);
        if (_completed.TryGetValue(key, out EventDeliveryResult? completed))
        {
            return completed;
        }

        List<EventCommitment> commitments = [];
        RegistrySnapshot roster = registry.Snapshot();
        foreach (DispatchOutcome outcome in dispatch.Outcomes)
        {
            if (outcome.Command is { SetpointKw: < 0 } command && registry.Find(command.DeviceId) is { } device)
            {
                bool netMetered = roster.DevicesByHome[device.HomeId]
                    .Any(item => item.Kind == Contracts.V1.DeviceKind.SolarPv);
                commitments.Add(new(command.DeviceId, device.HomeId, -command.SetpointKw, netMetered));
            }
        }

        if (commitments.Count != dispatch.Outcomes.Count(outcome => outcome.Command is not null) || commitments.Count == 0)
        {
            return null;
        }

        uint[] homes = [.. commitments.Select(item => item.HomeId).Distinct()];
        IReadOnlyList<Contracts.V1.MeterInterval> readings = await meters.ReadAsync(homes,
            Math.Max(0, entry.TriggerSimTimeSeconds - EventDelivery.BaselineSeconds),
            entry.TriggerSimTimeSeconds + entry.DurationSeconds, ct).ConfigureAwait(false);
        EventDeliveryResult result = EventDelivery.Measure(entry, commitments, readings,
            [.. fired.Where(item => item.Attempt.Attempted && item.Entry != entry).Select(item => item.Entry)]);
        if (result.MeasuredKwh.HasValue)
        {
            _completed.TryAdd(key, result);
        }

        return result;
    }
}
