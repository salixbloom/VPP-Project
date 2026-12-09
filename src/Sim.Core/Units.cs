namespace Sim.Core;

/// <summary>
/// The unit and sign conventions, in code. See <c>docs/decisions/0001-sign-convention.md</c>
/// and <c>docs/decisions/0002-units.md</c>.
/// <para>
/// Positive kW means drawing from the grid; negative kW means exporting to it. Energy is kWh,
/// power is kW, durations are seconds. Anything that is inherently one-directional - grid import
/// for billing, export for compensation - must go through the explicit converters here rather than
/// reading a raw signed value.
/// </para>
/// </summary>
public static class Units
{
    /// <summary>
    /// The single power-to-energy conversion constant in the system. kW x h = kWh, and durations
    /// are carried in seconds (decision 0003), so this is the only factor needed.
    /// </summary>
    public const double SecondsPerHour = 3600.0;

    /// <summary>
    /// Energy in kWh delivered by a constant <paramref name="powerKw"/> held for
    /// <paramref name="seconds"/>. Sign is preserved: exporting power yields negative energy.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="seconds"/> is negative or not finite.
    /// </exception>
    public static double EnergyKwhFromPowerKw(double powerKw, double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(seconds), seconds, "Duration must be finite and non-negative.");
        }

        return powerKw * seconds / SecondsPerHour;
    }

    /// <summary>
    /// The constant power in kW that would deliver <paramref name="energyKwh"/> over
    /// <paramref name="seconds"/>. The inverse of <see cref="EnergyKwhFromPowerKw"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="seconds"/> is not finite, or is zero or negative. A zero-length interval has
    /// no average power, so returning zero or infinity would both be wrong.
    /// </exception>
    public static double AveragePowerKwFromEnergyKwh(double energyKwh, double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(seconds), seconds, "Duration must be finite and strictly positive.");
        }

        return energyKwh * SecondsPerHour / seconds;
    }

    /// <summary>
    /// Grid import in kW as a non-negative magnitude: <paramref name="netKw"/> when drawing, else
    /// zero. This is the quantity a meter bills for.
    /// </summary>
    public static double ToGridImportKw(double netKw) => netKw > 0.0 ? netKw : 0.0;

    /// <summary>
    /// Grid export in kW as a non-negative magnitude: the absolute value of
    /// <paramref name="netKw"/> when exporting, else zero. This is the quantity an export tariff
    /// compensates.
    /// </summary>
    public static double ToGridExportKw(double netKw) => netKw < 0.0 ? -netKw : 0.0;

    /// <summary>
    /// Recombines separately measured import and export magnitudes into one signed net value,
    /// restoring the convention of decision 0001.
    /// </summary>
    public static double NetKwFromImportExport(double importKw, double exportKw) =>
        importKw - exportKw;
}
