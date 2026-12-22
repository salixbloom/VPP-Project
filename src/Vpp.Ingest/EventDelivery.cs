using Contracts.V1;
using Vpp.Settlement;

namespace Vpp.Ingest;

internal sealed record EventCommitment(uint DeviceId, uint HomeId, float CommittedKw, bool NetMetered = false);
internal sealed record EventDeviceDelivery(uint DeviceId, uint HomeId, float CommittedKw, decimal MeasuredKwh, bool NetMetered = false);
internal sealed record EventDeliveryResult(int ExpectedHomes, int MeteredHomes, decimal? MeasuredKwh,
    IReadOnlyList<EventDeviceDelivery> Devices);

/// <summary>Measures each dispatched home once against its recent non-event meters.</summary>
internal static class EventDelivery
{
    internal const int MeterSeconds = 300;
    internal const int BaselineSeconds = 900;

    internal static bool IsMeterAligned(DispatchScheduleEntry entry) =>
        entry.TriggerSimTimeSeconds >= 2 * MeterSeconds && entry.TriggerSimTimeSeconds % MeterSeconds == 0
        && entry.DurationSeconds > 0 && entry.DurationSeconds % MeterSeconds == 0
        && entry.TriggerSimTimeSeconds <= long.MaxValue - entry.DurationSeconds;

    internal static bool HasOverlap(DispatchScheduleEntry entry, IReadOnlyList<DispatchScheduleEntry> scheduled) =>
        scheduled.Count(other => other.CircuitId == entry.CircuitId
            && other.TriggerSimTimeSeconds < entry.TriggerSimTimeSeconds + entry.DurationSeconds
            && other.TriggerSimTimeSeconds + other.DurationSeconds > entry.TriggerSimTimeSeconds) > 1;

    internal static EventDeliveryResult Measure(DispatchScheduleEntry entry,
        IReadOnlyList<EventCommitment> commitments, IReadOnlyList<MeterInterval> readings,
        IReadOnlyList<DispatchScheduleEntry> previousEvents)
    {
        var homes = commitments.GroupBy(item => item.HomeId).ToArray();
        long start = entry.TriggerSimTimeSeconds;
        long end = start + entry.DurationSeconds;
        ILookup<uint, MeterInterval> byHome = readings.ToLookup(meter => meter.HomeId);
        List<EventDeviceDelivery> results = [];
        int measuredHomes = 0;
        decimal total = 0;

        foreach (var home in homes)
        {
            MeterInterval[] baseline = [.. byHome[home.Key].Where(meter =>
                meter.IntervalDurationSeconds == MeterSeconds && meter.IntervalStartSeconds >= start - BaselineSeconds
                && meter.IntervalStartSeconds <= start - MeterSeconds
                && !previousEvents.Any(previous => previous.CircuitId == entry.CircuitId
                    && previous.TriggerSimTimeSeconds < meter.IntervalStartSeconds + MeterSeconds
                    && previous.TriggerSimTimeSeconds + previous.DurationSeconds > meter.IntervalStartSeconds))];
            MeterInterval[] during = [.. byHome[home.Key].Where(meter =>
                meter.IntervalDurationSeconds == MeterSeconds && meter.IntervalStartSeconds >= start
                && meter.IntervalStartSeconds < end).OrderBy(meter => meter.IntervalStartSeconds)];

            if (baseline.Length < 2 || during.Length != entry.DurationSeconds / MeterSeconds
                || during.Where((meter, index) => meter.IntervalStartSeconds != start + (long)index * MeterSeconds).Any())
            {
                continue;
            }

            decimal delivered = during.Sum(meter => DeliveryMeasurement.MeasuredDeliveryKwh(baseline, meter));
            measuredHomes++;
            total += delivered;
            EventCommitment[] members = [.. home.OrderBy(device => device.DeviceId)];
            decimal committed = members.Sum(device => (decimal)device.CommittedKw);
            decimal assigned = 0;
            for (int index = 0; index < members.Length; index++)
            {
                EventCommitment device = members[index];
                decimal share = index == members.Length - 1
                    ? delivered - assigned : delivered * (decimal)device.CommittedKw / committed;
                results.Add(new EventDeviceDelivery(device.DeviceId, device.HomeId, device.CommittedKw, share, device.NetMetered));
                assigned += share;
            }
        }

        bool complete = measuredHomes == homes.Length && homes.Length > 0;
        return new EventDeliveryResult(homes.Length, measuredHomes, complete ? total : null,
            complete ? results : []);
    }
}
