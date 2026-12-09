using CsCheck;
using Shouldly;
using Sim.Core;
using Xunit;

namespace Sim.Core.Tests;

/// <summary>
/// PLAN.md 0.3: "Unit tests for unit/sign helper functions (e.g. ToGridImportKw, interval energy
/// from power)." Guards the conventions in docs/decisions/0001-sign-convention.md and 0002-units.md.
/// </summary>
[Trait("Category", "Unit")]
public class UnitsTests
{
    [Fact]
    public void One_kilowatt_for_one_hour_is_one_kilowatt_hour()
    {
        Units.EnergyKwhFromPowerKw(1.0, Units.SecondsPerHour).ShouldBe(1.0);
    }

    [Fact]
    public void Energy_over_a_five_minute_interval_matches_the_market_step()
    {
        // Decision 0004: 5 min market and meter intervals. 12 kW for 5 min is 1 kWh.
        Units.EnergyKwhFromPowerKw(12.0, 300.0).ShouldBe(1.0, 1e-12);
    }

    [Fact]
    public void Exporting_power_yields_negative_energy()
    {
        // Decision 0001: negative kW is export, and the sign must survive integration.
        Units.EnergyKwhFromPowerKw(-2.0, Units.SecondsPerHour).ShouldBe(-2.0);
    }

    [Fact]
    public void Zero_duration_has_no_energy()
    {
        Units.EnergyKwhFromPowerKw(5.0, 0.0).ShouldBe(0.0);
    }

    [Fact]
    public void Negative_duration_is_rejected()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => Units.EnergyKwhFromPowerKw(1.0, -1.0));
    }

    [Fact]
    public void Average_power_inverts_interval_energy()
    {
        Units.AveragePowerKwFromEnergyKwh(1.0, Units.SecondsPerHour).ShouldBe(1.0);
        Units.AveragePowerKwFromEnergyKwh(1.0, 300.0).ShouldBe(12.0, 1e-12);
    }

    [Fact]
    public void Average_power_over_a_zero_length_interval_is_rejected()
    {
        // Returning 0 or infinity would both be wrong, so this must throw rather than guess.
        Should.Throw<ArgumentOutOfRangeException>(
            () => Units.AveragePowerKwFromEnergyKwh(1.0, 0.0));
    }

    [Theory]
    [InlineData(5.0, 5.0, 0.0)]    // drawing from the grid
    [InlineData(-5.0, 0.0, 5.0)]   // exporting to the grid
    [InlineData(0.0, 0.0, 0.0)]    // balanced
    public void Import_and_export_split_a_signed_net_value(
        double netKw, double expectedImportKw, double expectedExportKw)
    {
        Units.ToGridImportKw(netKw).ShouldBe(expectedImportKw);
        Units.ToGridExportKw(netKw).ShouldBe(expectedExportKw);
    }

    [Fact]
    public void Import_and_export_are_never_negative()
    {
        Units.ToGridImportKw(-100.0).ShouldBe(0.0);
        Units.ToGridExportKw(100.0).ShouldBe(0.0);
    }
}

/// <summary>
/// PLAN.md 0.3: "Property test: converting power to energy to average power round-trips within
/// tolerance." Property tests use CsCheck; a failing case prints its seed so it can be replayed
/// (AGENTS.md: no randomness without a fixed seed).
/// </summary>
[Trait("Category", "Property")]
public class UnitsPropertyTests
{
    // Residential power in kW (decision 0002 keeps these in a human range), and durations from one
    // physics step (1 s, decision 0004) up to a full day.
    private static readonly Gen<double> PowerKw = Gen.Double[-100.0, 100.0];
    private static readonly Gen<double> DurationSeconds = Gen.Double[1.0, 86_400.0];

    [Fact]
    public void Power_to_energy_to_average_power_round_trips()
    {
        Gen.Select(PowerKw, DurationSeconds).Sample((powerKw, seconds) =>
        {
            double energyKwh = Units.EnergyKwhFromPowerKw(powerKw, seconds);
            double roundTripped = Units.AveragePowerKwFromEnergyKwh(energyKwh, seconds);

            // Two multiplications and two divisions, so a relative tolerance is the honest bound;
            // an absolute one would be too loose at 100 kW and too tight near zero.
            return Math.Abs(roundTripped - powerKw) <= 1e-9 * Math.Max(1.0, Math.Abs(powerKw));
        });
    }

    [Fact]
    public void Import_minus_export_always_reconstructs_the_net_value()
    {
        PowerKw.Sample(netKw =>
        {
            double importKw = Units.ToGridImportKw(netKw);
            double exportKw = Units.ToGridExportKw(netKw);

            return importKw >= 0.0
                && exportKw >= 0.0
                && Units.NetKwFromImportExport(importKw, exportKw) == netKw;
        });
    }

    [Fact]
    public void At_most_one_of_import_or_export_is_ever_non_zero()
    {
        // A meter cannot import and export simultaneously; this is what makes the split lossless.
        PowerKw.Sample(netKw =>
            Units.ToGridImportKw(netKw) == 0.0 || Units.ToGridExportKw(netKw) == 0.0);
    }

    [Fact]
    public void Energy_scales_linearly_with_duration()
    {
        Gen.Select(PowerKw, DurationSeconds).Sample((powerKw, seconds) =>
        {
            double single = Units.EnergyKwhFromPowerKw(powerKw, seconds);
            double doubled = Units.EnergyKwhFromPowerKw(powerKw, seconds * 2.0);

            return Math.Abs(doubled - 2.0 * single) <= 1e-9 * Math.Max(1.0, Math.Abs(single));
        });
    }
}
