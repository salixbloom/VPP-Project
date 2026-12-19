namespace Vpp.Dispatch;

/// <summary>One device's share of an aggregate "deliver X kW" target.</summary>
/// <param name="DeviceId">The device.</param>
/// <param name="SetpointKw">
/// Its allocated setpoint - decision 0001: negative, since an aggregate target is always a
/// discharge/export request.
/// </param>
public readonly record struct Allocation(uint DeviceId, float SetpointKw);

/// <summary>
/// Splits an aggregate discharge target across candidates by effective capacity -
/// <c>PLAN-phase2.md</c> 2.6's "split the target by availability, state of charge" (decision
/// 0058). Deliberately not <see cref="Dispatcher"/>'s own job: computing each candidate's
/// capacity mixes in domain knowledge (confidence, reserve floor, duration) that
/// <see cref="Dispatcher.DispatchTarget"/> already owns, so this stays a pure arithmetic split
/// over numbers the caller has already worked out - easy to test without a registry or fleet
/// state at all.
/// </summary>
public static class TargetAllocator
{
    /// <summary>
    /// Greedily assigns the largest-capacity candidates first, so the fewest devices are
    /// committed and the rest remain untouched as reserve for
    /// <see cref="Dispatcher.DispatchTarget"/>'s backfill pass. Stops once the target is met or
    /// capacity runs out - never allocates more than <paramref name="targetKw"/> in total.
    /// </summary>
    /// <param name="candidates">Each candidate's effective discharge capacity, kW (magnitude).</param>
    /// <param name="targetKw">The aggregate target, kW (magnitude).</param>
    /// <returns>
    /// Each allocated device's negative setpoint. Omits any candidate given a zero share - a
    /// candidate with zero or negative capacity, or one reached only after the target was
    /// already fully met.
    /// </returns>
    public static IReadOnlyList<Allocation> Allocate(
        IReadOnlyList<(uint DeviceId, float CapacityKw)> candidates, float targetKw)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        if (targetKw <= 0f)
        {
            return [];
        }

        List<Allocation> allocations = [];
        float remaining = targetKw;

        foreach ((uint deviceId, float capacityKw) in candidates.OrderByDescending(c => c.CapacityKw))
        {
            if (remaining <= 0f)
            {
                break;
            }

            float share = Math.Min(remaining, Math.Max(0f, capacityKw));
            if (share <= 0f)
            {
                continue;
            }

            allocations.Add(new Allocation(deviceId, -share));
            remaining -= share;
        }

        return allocations;
    }
}
