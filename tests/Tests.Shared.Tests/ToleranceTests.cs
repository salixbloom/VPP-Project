using Shouldly;
using Tests.Shared;
using Xunit;

namespace Tests.Shared.Tests;

/// <summary>
/// Tests the tolerance helpers themselves.
/// <para>
/// A test helper is worth testing precisely because nothing else will catch it: a comparison that
/// wrongly reports "close" makes every test that uses it pass regardless of the code under test.
/// The cases below are chosen to pin the two failure directions - too permissive and too strict -
/// rather than to demonstrate that the happy path works.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class ToleranceTests
{
    [Fact]
    public void Identical_values_are_close()
    {
        Tolerance.IsClose(1.0, 1.0).ShouldBeTrue();
        Tolerance.IsClose(0.0, 0.0).ShouldBeTrue();
        Tolerance.IsClose(-5.5, -5.5).ShouldBeTrue();
    }

    /// <summary>
    /// The case a purely relative tolerance cannot handle. Near zero, every nonzero value is
    /// infinitely far away in relative terms, so the absolute floor has to carry the comparison.
    /// </summary>
    [Fact]
    public void Near_zero_is_governed_by_the_absolute_floor()
    {
        Tolerance.IsClose(0.0, 1e-9).ShouldBeTrue("below the absolute floor");
        Tolerance.IsClose(0.0, 1e-3).ShouldBeFalse("far above the absolute floor");
    }

    /// <summary>
    /// The case a purely absolute tolerance cannot handle. A substation carries tens of MW, where
    /// a fixed 1e-6 epsilon would reject every legitimate reordering of a large sum.
    /// </summary>
    [Fact]
    public void Large_values_are_governed_by_the_relative_tolerance()
    {
        // 20 MW with a 1 W difference: absolutely huge compared to 1e-6, relatively negligible.
        Tolerance.IsClose(20_000_000.0, 20_000_000.001).ShouldBeTrue();

        // 1% off at the same scale must fail, or the comparison is worthless.
        Tolerance.IsClose(20_000_000.0, 20_200_000.0).ShouldBeFalse();
    }

    [Fact]
    public void Tolerances_are_overridable()
    {
        Tolerance.IsClose(1.0, 1.05, relative: 0.1).ShouldBeTrue();
        Tolerance.IsClose(1.0, 1.05, relative: 0.01).ShouldBeFalse();
        Tolerance.IsClose(1.0, 1.05, relative: 0.0, absolute: 0.1).ShouldBeTrue();
    }

    /// <summary>
    /// NaN must never compare close, including to itself. A NaN reaching an assertion means the
    /// model produced one, which is a bug worth failing on rather than quietly matching.
    /// </summary>
    [Fact]
    public void Nan_is_never_close_to_anything()
    {
        Tolerance.IsClose(double.NaN, double.NaN).ShouldBeFalse();
        Tolerance.IsClose(double.NaN, 1.0).ShouldBeFalse();
        Tolerance.IsClose(1.0, double.NaN).ShouldBeFalse();
    }

    [Fact]
    public void Infinities_compare_only_to_the_same_infinity()
    {
        Tolerance.IsClose(double.PositiveInfinity, double.PositiveInfinity).ShouldBeTrue();
        Tolerance.IsClose(double.NegativeInfinity, double.NegativeInfinity).ShouldBeTrue();
        Tolerance.IsClose(double.PositiveInfinity, double.NegativeInfinity).ShouldBeFalse();
        Tolerance.IsClose(double.PositiveInfinity, 1e300).ShouldBeFalse();
    }

    [Fact]
    public void A_failing_scalar_comparison_names_the_quantity_and_both_values()
    {
        ToleranceException exception = Should.Throw<ToleranceException>(
            () => Tolerance.ShouldBeClose(1.0, 2.0, "substation load kW"));

        // The message is the whole value of the helper over a bare assert: it must say what
        // diverged and by how much, or a CI failure is unactionable.
        exception.Message.ShouldContain("substation load kW");
        exception.Message.ShouldContain("1");
        exception.Message.ShouldContain("2");
        exception.Message.ShouldContain("absolute");
    }

    [Fact]
    public void Matching_trajectories_pass()
    {
        double[] expected = [1.0, 2.0, 3.0];
        double[] actual = [1.0, 2.0, 3.0];

        Tolerance.ShouldBeClose(expected, actual);
    }

    [Fact]
    public void A_trajectory_of_a_different_length_fails_on_length_not_tolerance()
    {
        ToleranceException exception = Should.Throw<ToleranceException>(
            () => Tolerance.ShouldBeClose([1.0, 2.0], [1.0], "load"));

        exception.Message.ShouldContain("2 samples");
        exception.Message.ShouldContain("got 1");
    }

    /// <summary>
    /// Both numbers in the failure matter: the first divergence says where behaviour changed, the
    /// count says whether it was one glitch or systematic drift.
    /// </summary>
    [Fact]
    public void A_diverging_trajectory_reports_the_first_index_and_the_count()
    {
        double[] expected = [1.0, 2.0, 3.0, 4.0];
        double[] actual = [1.0, 2.0, 9.0, 9.0];

        ToleranceException exception = Should.Throw<ToleranceException>(
            () => Tolerance.ShouldBeClose(expected, actual, "trajectory"));

        exception.Message.ShouldContain("2 of 4");
        exception.Message.ShouldContain("index 2");
    }

    /// <summary>
    /// A total over N steps is allowed sqrt(N) times the per-step tolerance, so a difference that
    /// fails as a single comparison can legitimately pass as a 10,000-step total.
    /// </summary>
    [Fact]
    public void A_total_scales_its_tolerance_by_the_square_root_of_the_step_count()
    {
        const double Expected = 1000.0;
        const double Drifted = 1000.0 + (0.5 * Tolerance.DefaultRelative * 1000.0 * 100.0);

        // 10,000 steps -> sqrt = 100, so the allowance is 100x the single-value tolerance.
        Tolerance.ShouldBeCloseTotal(Expected, Drifted, stepCount: 10_000, "energy kWh");

        // The same difference at one step is far outside tolerance.
        Should.Throw<ToleranceException>(
            () => Tolerance.ShouldBeClose(Expected, Drifted, "energy kWh"));
    }

    [Fact]
    public void A_total_still_rejects_real_drift()
    {
        // 1% off cannot be excused by rounding, at any step count.
        Should.Throw<ToleranceException>(
            () => Tolerance.ShouldBeCloseTotal(1000.0, 1010.0, stepCount: 10_000, "energy kWh"));
    }

    [Fact]
    public void A_total_requires_at_least_one_step()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => Tolerance.ShouldBeCloseTotal(1.0, 1.0, stepCount: 0));
    }

    [Fact]
    public void Null_trajectories_throw()
    {
        Should.Throw<ArgumentNullException>(() => Tolerance.ShouldBeClose(null!, [1.0]));
        Should.Throw<ArgumentNullException>(() => Tolerance.ShouldBeClose([1.0], null!));
    }
}
