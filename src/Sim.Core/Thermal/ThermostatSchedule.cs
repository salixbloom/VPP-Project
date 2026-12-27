namespace Sim.Core.Thermal;

/// <summary>
/// One entry in a thermostat schedule: the setpoints that apply from
/// <see cref="StartSecondOfDay"/> until the next entry begins.
/// </summary>
/// <param name="StartSecondOfDay">
/// Local second of day this window starts at, in <c>[0, 86400)</c>.
/// </param>
/// <param name="HeatingC">Heat below this, °C.</param>
/// <param name="CoolingC">Cool above this, °C.</param>
public readonly record struct SetpointWindow(int StartSecondOfDay, float HeatingC, float CoolingC);

/// <summary>
/// A daily thermostat schedule: what <c>PLAN.md</c> 1.3 means by "schedules (including setbacks)".
/// <para>
/// A setback is not a separate concept here, it is just a window with a lower heating setpoint -
/// night and away periods are the same mechanism. Modelling it that way is what makes
/// "setback recovery" detectable: the controller sees the setpoint step up when the next window
/// begins, and that step is precisely the condition backup heat exists for (see
/// <see cref="HvacEquipment.NeedsBackup"/>).
/// </para>
/// <para>
/// <b>The schedule repeats daily and ignores the day of the week.</b> Weekday/weekend differences
/// and occupant-driven overrides are 1.6's territory - occupants are what make a schedule deviate -
/// and inventing them here would be the mistake decision 0036 avoided twice already. The shape
/// chosen does not block it: 1.6 can select a different schedule per home per day without changing
/// this type.
/// </para>
/// <para>
/// <b>Local time is passed in, not assumed.</b> Decision 0003 makes sim time a <c>long</c> count of
/// seconds since a fixed epoch, which is UTC; people set thermostats by the clock on the wall. So
/// the offset is an explicit argument to <see cref="At"/> rather than a hidden constant.
/// <b>Daylight saving is deliberately not modelled</b> - a fixed offset means a simulated
/// Spokane summer runs an hour off local wall-clock. That is recorded rather than hidden because it
/// shifts the evening peak by an hour, which matters to 1.13's validation against real load shapes;
/// if it turns out to matter, a time-zone-aware offset belongs with 1.12's scenario runner, which
/// owns the calendar.
/// </para>
/// </summary>
public sealed class ThermostatSchedule
{
    /// <summary>Seconds in a day.</summary>
    public const int SecondsPerDay = 86_400;

    private readonly SetpointWindow[] _windows;

    /// <summary>
    /// Creates a schedule from windows that must be sorted by start time, non-empty, and must
    /// begin at second 0 so that every instant of the day is covered.
    /// </summary>
    /// <param name="windows">The windows, sorted ascending by <see cref="SetpointWindow.StartSecondOfDay"/>.</param>
    /// <exception cref="ArgumentException">
    /// The windows are empty, do not start at 0, are not strictly ascending, fall outside the day,
    /// or have a heating setpoint at or above the cooling setpoint.
    /// </exception>
    public ThermostatSchedule(params SetpointWindow[] windows)
    {
        ArgumentNullException.ThrowIfNull(windows);

        if (windows.Length == 0)
        {
            throw new ArgumentException(
                "A schedule needs at least one window; an empty one would leave the setpoint " +
                "undefined at every instant.", nameof(windows));
        }

        if (windows[0].StartSecondOfDay != 0)
        {
            // Checked rather than wrapped: a schedule starting at 06:00 would leave midnight to
            // 06:00 covered by the LAST window, which is probably what the author meant but is a
            // guess. Requiring an explicit first window makes the night setback visible.
            throw new ArgumentException(
                $"The first window must start at second 0 so the whole day is covered, but starts " +
                $"at {windows[0].StartSecondOfDay}.", nameof(windows));
        }

        for (int i = 0; i < windows.Length; i++)
        {
            SetpointWindow window = windows[i];

            if (window.StartSecondOfDay is < 0 or >= SecondsPerDay)
            {
                throw new ArgumentException(
                    $"Window {i} starts at second {window.StartSecondOfDay}, outside [0, " +
                    $"{SecondsPerDay}).", nameof(windows));
            }

            if (i > 0 && window.StartSecondOfDay <= windows[i - 1].StartSecondOfDay)
            {
                throw new ArgumentException(
                    $"Window {i} starts at second {window.StartSecondOfDay}, which is not after " +
                    $"window {i - 1} at {windows[i - 1].StartSecondOfDay}: windows must be sorted " +
                    "and must not overlap.", nameof(windows));
            }

            if (window.HeatingC >= window.CoolingC)
            {
                // Both modes would be satisfied nowhere and would fight everywhere. Rejecting it
                // here is the only place that can: by the time the controller sees it, it looks
                // like rapid cycling rather than a bad schedule.
                throw new ArgumentException(
                    $"Window {i} has heating setpoint {window.HeatingC} °C at or above cooling " +
                    $"setpoint {window.CoolingC} °C, which leaves no satisfied band.",
                    nameof(windows));
            }
        }

        _windows = [.. windows];
    }

    /// <summary>The windows, in order.</summary>
    public ReadOnlySpan<SetpointWindow> Windows => _windows;

    /// <summary>
    /// A conventional schedule: an overnight setback, a daytime away setback, and comfort in the
    /// morning and evening. Used as the default archetype schedule and by tests that need a
    /// realistic shape rather than a contrived one.
    /// </summary>
    /// <remarks>
    /// Setpoints follow common US residential practice: ~20 °C (68 °F) comfort heating, ~2.8 °C
    /// (5 °F) of setback, 24 °C (75 °F) cooling. These are conventions, not measurements, and
    /// 1.13 is what will check the resulting load shapes against reality.
    /// </remarks>
    public static ThermostatSchedule Conventional { get; } = new(
        new SetpointWindow(0, 17.2f, 26.7f),                  // 00:00 night setback
        new SetpointWindow(6 * 3600, 20.0f, 24.0f),           // 06:00 morning comfort
        new SetpointWindow(8 * 3600, 17.2f, 26.7f),           // 08:00 away setback
        new SetpointWindow(17 * 3600, 20.0f, 24.0f),          // 17:00 evening comfort
        new SetpointWindow(22 * 3600, 17.2f, 26.7f));         // 22:00 night setback

    /// <summary>
    /// The setpoints in force at a given sim time.
    /// </summary>
    /// <param name="simTimeSeconds">Sim time, seconds since the epoch (decision 0003).</param>
    /// <param name="utcOffsetSeconds">
    /// Seconds to add to sim time to get local time; negative west of UTC. Spokane standard time
    /// is -8 h, so <c>-28800</c>.
    /// </param>
    /// <returns>The window covering that instant.</returns>
    public SetpointWindow At(long simTimeSeconds, int utcOffsetSeconds)
    {
        int secondOfDay = LocalSecondOfDay(simTimeSeconds, utcOffsetSeconds);

        // Linear scan backwards: schedules have a handful of windows, so this beats a binary
        // search and has no branch-misprediction surprises in the hot path. The first window is
        // guaranteed to start at 0, so this always finds one.
        for (int i = _windows.Length - 1; i >= 0; i--)
        {
            if (_windows[i].StartSecondOfDay <= secondOfDay)
            {
                return _windows[i];
            }
        }

        // Unreachable: the constructor guarantees _windows[0].StartSecondOfDay == 0 and
        // secondOfDay >= 0. Kept as a throw rather than returning _windows[0] so that a future
        // change which breaks that invariant fails loudly instead of silently using midnight.
        throw new InvalidOperationException(
            $"No schedule window covers local second {secondOfDay}, which should be impossible " +
            "because the first window must start at 0.");
    }

    /// <summary>
    /// Local second of day for a sim time, handling negative offsets without producing a negative
    /// result.
    /// </summary>
    /// <param name="simTimeSeconds">Sim time, seconds since the epoch.</param>
    /// <param name="utcOffsetSeconds">Offset from UTC in seconds.</param>
    /// <returns>A value in <c>[0, 86400)</c>.</returns>
    public static int LocalSecondOfDay(long simTimeSeconds, int utcOffsetSeconds)
    {
        // C#'s % keeps the sign of the dividend, so a pre-epoch time or a negative offset would
        // otherwise give a negative second of day and select the wrong window. The double modulo
        // is the standard fix and is cheaper than a branch on sign.
        long local = simTimeSeconds + utcOffsetSeconds;
        long secondOfDay = ((local % SecondsPerDay) + SecondsPerDay) % SecondsPerDay;
        return (int)secondOfDay;
    }
}
