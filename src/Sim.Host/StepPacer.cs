namespace Sim.Host;

/// <summary>
/// Times steps against a running schedule (decision 0083). Waiting out each step on its own loses
/// whatever the operating system oversleeps, about half the pace at 60x on Windows. Here a late
/// step shortens the following waits instead.
/// </summary>
internal sealed class StepPacer(TimeProvider clock)
{
    /// <summary>
    /// The most lateness that is made up. Beyond this the machine cannot keep up, or was
    /// interrupted, and a long rush to recover would not look like the requested speed either.
    /// </summary>
    internal static readonly TimeSpan MaxDebt = TimeSpan.FromMilliseconds(500);

    private double _speed;
    private long _start;
    private long _steps;

    /// <summary>How long to wait after finishing a step, or zero to go straight on. Speed 0 is unpaced.</summary>
    internal TimeSpan AfterStep(double speed)
    {
        long now = clock.GetTimestamp();
        if (speed != _speed || speed <= 0)
        {
            Restart(speed, now);
        }

        if (speed <= 0)
        {
            return TimeSpan.Zero;
        }

        _steps++;
        TimeSpan wait = TimeSpan.FromSeconds(_steps / speed) - clock.GetElapsedTime(_start, now);
        if (wait < -MaxDebt)
        {
            Restart(speed, now);
        }

        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    /// <summary>Starts a new schedule, so time spent paused is not made up.</summary>
    internal void Reset() => _speed = 0;

    private void Restart(double speed, long now)
    {
        _speed = speed;
        _start = now;
        _steps = 0;
    }
}
