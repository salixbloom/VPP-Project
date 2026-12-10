using Shouldly;
using Sim.CityBuilder;
using Xunit;

namespace Sim.CityBuilder.Tests;

/// <summary>
/// Tests the command-line parser.
/// <para>
/// Worth testing despite being "just argument parsing": this tool produces the engine's input, so a
/// silently ignored flag would generate a city with default parameters while appearing to honour
/// the request, and every result computed from it would be wrong in a way nothing downstream could
/// detect. The strictness - unknown flags rejected, every flag requiring a value - is the point,
/// and these are the tests that hold it.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class CityOptionsTests
{
    [Fact]
    public void No_arguments_shows_help_rather_than_building_a_default_city()
    {
        CityOptions options = CityOptions.Parse([]);

        // Help, not a silent default build: writing a city nobody asked for to an unspecified path
        // would be the worst of the available behaviours.
        options.ShowHelp.ShouldBeTrue();
    }

    [Fact]
    public void Help_is_recognised_in_both_forms()
    {
        CityOptions.Parse(["--help"]).ShowHelp.ShouldBeTrue();
        CityOptions.Parse(["-h"]).ShowHelp.ShouldBeTrue();

        // Even alongside other flags: asking for help should never also build something.
        CityOptions.Parse(["--out", "x.bin", "--help"]).ShowHelp.ShouldBeTrue();
    }

    [Fact]
    public void Every_size_parameter_is_parsed()
    {
        CityOptions options = CityOptions.Parse([
            "--out", "city.bin",
            "--homes", "5000",
            "--substations", "3",
            "--circuits", "25",
            "--transformers-per-circuit", "8",
            "--homes-per-transformer", "40",
            "--seed", "12345",
        ]);

        options.ShowHelp.ShouldBeFalse();
        options.OutputPath.ShouldBe("city.bin");
        options.Parameters.HomeCount.ShouldBe(5000);
        options.Parameters.SubstationCount.ShouldBe(3);
        options.Parameters.CircuitCount.ShouldBe(25);
        options.Parameters.TransformersPerCircuit.ShouldBe(8);
        options.Parameters.HomesPerTransformer.ShouldBe(40);
        options.Parameters.Seed.ShouldBe(12345UL);
    }

    [Fact]
    public void Every_adoption_rate_is_parsed()
    {
        CityOptions options = CityOptions.Parse([
            "--out", "city.bin",
            "--battery", "0.11",
            "--ev", "0.22",
            "--solar", "0.33",
            "--heat-pump", "0.44",
            "--water-heater", "0.55",
            "--enrollment", "0.66",
        ]);

        options.Parameters.Adoption.Battery.ShouldBe(0.11);
        options.Parameters.Adoption.EvCharger.ShouldBe(0.22);
        options.Parameters.Adoption.SolarPv.ShouldBe(0.33);
        options.Parameters.Adoption.HeatPump.ShouldBe(0.44);
        options.Parameters.Adoption.WaterHeater.ShouldBe(0.55);
        options.Parameters.Adoption.Enrollment.ShouldBe(0.66);
    }

    /// <summary>
    /// The failure this parser exists to prevent: a mistyped flag must not be ignored.
    /// </summary>
    [Fact]
    public void An_unknown_flag_is_rejected()
    {
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => CityOptions.Parse(["--out", "city.bin", "--homez", "100"]));

        exception.Message.ShouldContain("--homez");
    }

    [Fact]
    public void A_flag_without_a_value_is_rejected()
    {
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => CityOptions.Parse(["--out", "city.bin", "--homes"]));

        exception.Message.ShouldContain("--homes");
        exception.Message.ShouldContain("value");
    }

    [Fact]
    public void A_missing_output_path_is_rejected()
    {
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => CityOptions.Parse(["--homes", "100"]));

        exception.Message.ShouldContain("--out");
    }

    [Fact]
    public void A_non_numeric_value_is_rejected_by_name()
    {
        FormatException exception = Should.Throw<FormatException>(
            () => CityOptions.Parse(["--out", "city.bin", "--homes", "lots"]));

        // Naming both the flag and the bad value is what makes the message actionable.
        exception.Message.ShouldContain("--homes");
        exception.Message.ShouldContain("lots");
    }

    [Fact]
    public void A_non_numeric_fraction_is_rejected()
    {
        Should.Throw<FormatException>(
            () => CityOptions.Parse(["--out", "city.bin", "--battery", "half"]));
    }

    [Fact]
    public void A_negative_seed_is_rejected_rather_than_wrapping()
    {
        // The seed is a ulong. Accepting "-1" and wrapping it to 18446744073709551615 would make
        // two different command lines produce the same city, which undermines reproducibility.
        Should.Throw<FormatException>(
            () => CityOptions.Parse(["--out", "city.bin", "--seed", "-1"]));
    }

    /// <summary>
    /// Values are parsed with the invariant culture, so a machine whose locale uses a comma decimal
    /// separator still reads "0.25" as a quarter rather than failing or, worse, reading 25.
    /// </summary>
    [Fact]
    public void Fractions_are_parsed_with_the_invariant_culture()
    {
        CityOptions options = CityOptions.Parse(["--out", "city.bin", "--battery", "0.25"]);

        options.Parameters.Adoption.Battery.ShouldBe(0.25);
    }

    /// <summary>
    /// Parsing accepts values the generator will reject; validation is the generator's job, and
    /// splitting it that way keeps the parser's contract simple. This test pins which side reports
    /// what, so the CLI's error handling stays predictable.
    /// </summary>
    [Fact]
    public void Parsing_accepts_values_that_generation_will_reject()
    {
        CityOptions options = CityOptions.Parse(["--out", "city.bin", "--homes", "0"]);

        options.Parameters.HomeCount.ShouldBe(0);

        Should.Throw<ArgumentOutOfRangeException>(() => options.Parameters.Validate());
    }
}
