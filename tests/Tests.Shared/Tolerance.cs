using System.Globalization;

namespace Tests.Shared;

/// <summary>
/// Tolerance comparison for floating-point results and trajectories
/// (<c>PLAN.md</c> "Shared test infrastructure").
/// <para>
/// Exact equality is the wrong assertion for almost everything this project computes: state is
/// <see cref="float"/> by decision 0007, physics is integrated in 1 s steps by decision 0004, and
/// summing thousands of homes reorders error. These helpers make the tolerance an explicit,
/// reviewable part of each test instead of something buried in a hand-rolled <c>Math.Abs</c> check.
/// </para>
/// <para>
/// Deliberately not Shouldly extension methods: a trajectory comparison needs to report
/// <i>which</i> sample diverged and by how much, and a one-line <c>ShouldBe</c> failure message
/// cannot say that.
/// </para>
/// </summary>
public static class Tolerance
{
    /// <summary>
    /// Default relative tolerance for a single <see cref="float"/> comparison: a little looser than
    /// float epsilon so a different-but-equivalent order of operations passes, tight enough that a
    /// wrong coefficient does not.
    /// </summary>
    public const double DefaultRelative = 1e-5;

    /// <summary>
    /// Absolute floor, used when the expected value is at or near zero. A relative tolerance is
    /// meaningless there - every value is infinitely far from zero in relative terms - so one of
    /// the two must be absolute.
    /// </summary>
    public const double DefaultAbsolute = 1e-6;

    /// <summary>
    /// True when <paramref name="actual"/> is within tolerance of <paramref name="expected"/>.
    /// <para>
    /// Mixed absolute/relative: the comparison passes if <i>either</i> bound is satisfied. A purely
    /// relative test cannot handle expected zero, and a purely absolute one cannot handle the range
    /// this project spans - a single home draws fractions of a kW while a substation carries tens
    /// of MW, and one fixed epsilon cannot serve both.
    /// </para>
    /// </summary>
    /// <param name="expected">The expected value.</param>
    /// <param name="actual">The value produced.</param>
    /// <param name="relative">Relative tolerance; defaults to <see cref="DefaultRelative"/>.</param>
    /// <param name="absolute">Absolute tolerance; defaults to <see cref="DefaultAbsolute"/>.</param>
    public static bool IsClose(
        double expected, double actual, double? relative = null, double? absolute = null)
    {
        double rel = relative ?? DefaultRelative;
        double abs = absolute ?? DefaultAbsolute;

        if (double.IsNaN(expected) || double.IsNaN(actual))
        {
            // NaN is never "close" to anything, including itself. A NaN reaching an assertion is a
            // bug worth failing on rather than quietly matching another NaN.
            return false;
        }

        if (double.IsInfinity(expected) || double.IsInfinity(actual))
        {
            return expected.Equals(actual);
        }

        double difference = Math.Abs(expected - actual);
        return difference <= abs
            || difference <= rel * Math.Max(Math.Abs(expected), Math.Abs(actual));
    }

    /// <summary>
    /// Asserts a single value is within tolerance, naming the quantity in the failure.
    /// </summary>
    /// <param name="expected">The expected value.</param>
    /// <param name="actual">The value produced.</param>
    /// <param name="what">What is being compared, for the failure message.</param>
    /// <param name="relative">Relative tolerance; defaults to <see cref="DefaultRelative"/>.</param>
    /// <param name="absolute">Absolute tolerance; defaults to <see cref="DefaultAbsolute"/>.</param>
    /// <exception cref="ToleranceException">The values differ by more than the tolerance.</exception>
    public static void ShouldBeClose(
        double expected,
        double actual,
        string what = "value",
        double? relative = null,
        double? absolute = null)
    {
        if (IsClose(expected, actual, relative, absolute))
        {
            return;
        }

        double difference = Math.Abs(expected - actual);
        double scale = Math.Max(Math.Abs(expected), Math.Abs(actual));
        string relativeText = scale > 0
            ? (difference / scale).ToString("G4", CultureInfo.InvariantCulture)
            : "n/a";

        throw new ToleranceException(
            $"{what}: expected {expected.ToString("G9", CultureInfo.InvariantCulture)}, " +
            $"got {actual.ToString("G9", CultureInfo.InvariantCulture)} " +
            $"(absolute {difference.ToString("G4", CultureInfo.InvariantCulture)}, " +
            $"relative {relativeText}; " +
            $"allowed absolute {(absolute ?? DefaultAbsolute).ToString("G4", CultureInfo.InvariantCulture)} " +
            $"or relative {(relative ?? DefaultRelative).ToString("G4", CultureInfo.InvariantCulture)}).");
    }

    /// <summary>
    /// Compares two trajectories sample by sample
    /// (<c>PLAN.md</c>: "tolerance comparison of trajectories and totals").
    /// <para>
    /// Reports the <i>first</i> diverging sample and how many samples diverged in total. Both
    /// matter: the first says where the behaviour changed, the count says whether it was one glitch
    /// or a systematic drift, and that distinction is usually the difference between a rounding
    /// change and a wrong model.
    /// </para>
    /// </summary>
    /// <param name="expected">The expected trajectory.</param>
    /// <param name="actual">The trajectory produced.</param>
    /// <param name="what">What is being compared, for the failure message.</param>
    /// <param name="relative">Relative tolerance per sample.</param>
    /// <param name="absolute">Absolute tolerance per sample.</param>
    /// <exception cref="ToleranceException">
    /// The lengths differ, or any sample is outside tolerance.
    /// </exception>
    public static void ShouldBeClose(
        IReadOnlyList<double> expected,
        IReadOnlyList<double> actual,
        string what = "trajectory",
        double? relative = null,
        double? absolute = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        if (expected.Count != actual.Count)
        {
            // Length first: comparing a prefix of a shorter run against a longer one would report a
            // tolerance failure for what is really a different number of steps.
            throw new ToleranceException(
                $"{what}: expected {expected.Count} samples, got {actual.Count}.");
        }

        int firstBad = -1;
        int badCount = 0;

        for (int i = 0; i < expected.Count; i++)
        {
            if (!IsClose(expected[i], actual[i], relative, absolute))
            {
                badCount++;
                if (firstBad < 0)
                {
                    firstBad = i;
                }
            }
        }

        if (badCount == 0)
        {
            return;
        }

        double e = expected[firstBad];
        double a = actual[firstBad];

        throw new ToleranceException(
            $"{what}: {badCount} of {expected.Count} samples outside tolerance. " +
            $"First at index {firstBad}: expected {e.ToString("G9", CultureInfo.InvariantCulture)}, " +
            $"got {a.ToString("G9", CultureInfo.InvariantCulture)} " +
            $"(absolute {Math.Abs(e - a).ToString("G4", CultureInfo.InvariantCulture)}).");
    }

    /// <summary>
    /// Compares a conserved total, such as energy over a run.
    /// <para>
    /// Separate from <see cref="ShouldBeClose(double, double, string, double?, double?)"/> because a
    /// total accumulated over N steps carries roughly N times the per-step rounding error, so the
    /// same tolerance would be too tight. The caller passes the step count and the bound is scaled
    /// accordingly, which keeps the tolerance honest about why it is loose rather than just
    /// loosening it until the test passes.
    /// </para>
    /// </summary>
    /// <param name="expected">The expected total.</param>
    /// <param name="actual">The total produced.</param>
    /// <param name="stepCount">How many accumulation steps produced the total.</param>
    /// <param name="what">What is being compared, for the failure message.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="stepCount"/> is not positive.</exception>
    /// <exception cref="ToleranceException">The totals differ by more than the scaled tolerance.</exception>
    public static void ShouldBeCloseTotal(
        double expected, double actual, int stepCount, string what = "total")
    {
        if (stepCount <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(stepCount), stepCount, "A total must accumulate at least one step.");
        }

        // sqrt(N) rather than N: rounding errors of mixed sign partially cancel, so linear growth
        // is pessimistic enough to hide real drift. This is the standard random-walk bound.
        double scale = Math.Sqrt(stepCount);

        ShouldBeClose(
            expected,
            actual,
            $"{what} over {stepCount} steps",
            relative: DefaultRelative * scale,
            absolute: DefaultAbsolute * scale);
    }
}

/// <summary>Thrown when a tolerance comparison fails.</summary>
public sealed class ToleranceException : Exception
{
    /// <summary>Creates the exception with a message describing the divergence.</summary>
    public ToleranceException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public ToleranceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception with no message.</summary>
    public ToleranceException()
    {
    }
}
