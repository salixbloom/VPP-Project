using System.Globalization;

namespace Sim.CityBuilder;

/// <summary>
/// Command-line options for the city builder.
/// <para>
/// Hand-parsed rather than taking a parser package: decision 0012's toolchain policy keeps the
/// dependency list short and this is a dozen flags. Every flag must have a value and an unknown flag
/// is an error, because a silently ignored typo would produce a city with default parameters while
/// appearing to honour the request - and the city is the engine's input, so a wrong one quietly
/// invalidates everything downstream.
/// </para>
/// </summary>
internal sealed record CityOptions(
    string OutputPath, CityParameters Parameters, bool ShowHelp, string? SpokaneData = null, bool VerifySpokane = false)
{
    /// <summary>Usage text, printed for --help and on any input error.</summary>
    internal const string Usage =
        "Usage: sim-citybuilder --out <path> [options]\n" +
        "       sim-citybuilder --spokane <data-directory> --out <new-package-directory> [options]\n" +
        "       sim-citybuilder --verify-spokane <data-directory> --out <package-directory> [options]\n" +
        "\n" +
        "  --out <path>                      Where to write the city file (required)\n" +
        "  --homes <n>                       Total homes (default 1000)\n" +
        "  --substations <n>                 Substations (default 1)\n" +
        "  --circuits <n>                    Circuits, also the parallel region count (default 4)\n" +
        "  --transformers-per-circuit <n>    Transformers in each circuit (default 10)\n" +
        "  --homes-per-transformer <n>       Maximum homes on one transformer (default 30)\n" +
        "  --seed <n>                        City seed (default 1)\n" +
        "  --battery <fraction>              Battery adoption, 0..1 (default 0.05)\n" +
        "  --ev <fraction>                   EV charger adoption (default 0.10)\n" +
        "  --solar <fraction>                Solar PV adoption (default 0.15)\n" +
        "  --heat-pump <fraction>            Heat pump adoption (default 0.30)\n" +
        "  --water-heater <fraction>         Water heater adoption (default 0.40)\n" +
        "  --enrollment <fraction>           Fraction of devices enrolled (default 0.50)\n" +
        "  --help                            Show this message\n" +
        "\n" +
        "Home count is authoritative. circuits x transformers-per-circuit x homes-per-transformer\n" +
        "must be at least the home count, or the parameters are rejected.";

    /// <summary>Parses arguments.</summary>
    /// <param name="args">The raw arguments.</param>
    /// <exception cref="ArgumentException">A flag is unknown or missing its value.</exception>
    /// <exception cref="FormatException">A value is not a number.</exception>
    internal static CityOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0 || Array.Exists(args, a => a is "--help" or "-h"))
        {
            return new CityOptions(string.Empty, CityParameters.Small, ShowHelp: true);
        }

        string? outputPath = null;
        string? spokaneData = null;
        bool verifySpokane = false;
        bool syntheticOptions = false;
        CityParameters parameters = CityParameters.Small;
        AdoptionRates adoption = AdoptionRates.Default;

        for (int i = 0; i < args.Length; i += 2)
        {
            string flag = args[i];

            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"Option '{flag}' needs a value.", nameof(args));
            }

            string value = args[i + 1];

            syntheticOptions |= flag is "--homes" or "--substations" or "--circuits"
                or "--transformers-per-circuit" or "--homes-per-transformer" or "--heat-pump";
            switch (flag)
            {
                case "--spokane":
                case "--verify-spokane":
                    if (spokaneData is not null || string.IsNullOrWhiteSpace(value))
                    {
                        throw new ArgumentException("Specify one Spokane action and a source directory.", nameof(args));
                    }

                    spokaneData = value;
                    verifySpokane = flag == "--verify-spokane";
                    break;
                case "--out":
                    outputPath = value;
                    break;
                case "--homes":
                    parameters = parameters with { HomeCount = ParseInt(flag, value) };
                    break;
                case "--substations":
                    parameters = parameters with { SubstationCount = ParseInt(flag, value) };
                    break;
                case "--circuits":
                    parameters = parameters with { CircuitCount = ParseInt(flag, value) };
                    break;
                case "--transformers-per-circuit":
                    parameters = parameters with { TransformersPerCircuit = ParseInt(flag, value) };
                    break;
                case "--homes-per-transformer":
                    parameters = parameters with { HomesPerTransformer = ParseInt(flag, value) };
                    break;
                case "--seed":
                    parameters = parameters with { Seed = ParseULong(flag, value) };
                    break;
                case "--battery":
                    adoption = adoption with { Battery = ParseFraction(flag, value) };
                    break;
                case "--ev":
                    adoption = adoption with { EvCharger = ParseFraction(flag, value) };
                    break;
                case "--solar":
                    adoption = adoption with { SolarPv = ParseFraction(flag, value) };
                    break;
                case "--heat-pump":
                    adoption = adoption with { HeatPump = ParseFraction(flag, value) };
                    break;
                case "--water-heater":
                    adoption = adoption with { WaterHeater = ParseFraction(flag, value) };
                    break;
                case "--enrollment":
                    adoption = adoption with { Enrollment = ParseFraction(flag, value) };
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{flag}'.", nameof(args));
            }
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("--out is required.", nameof(args));
        }

        if (spokaneData is not null && syntheticOptions)
        {
            throw new ArgumentException("Spokane mode derives household, HVAC and topology counts from source data.", nameof(args));
        }

        return new CityOptions(outputPath, parameters with { Adoption = adoption }, ShowHelp: false, spokaneData, verifySpokane);
    }

    private static int ParseInt(string flag, string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : throw new FormatException($"Option '{flag}' needs a whole number, got '{value}'.");

    private static ulong ParseULong(string flag, string value) =>
        ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsed)
            ? parsed
            : throw new FormatException(
                $"Option '{flag}' needs a non-negative whole number, got '{value}'.");

    private static double ParseFraction(string flag, string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            ? parsed
            : throw new FormatException($"Option '{flag}' needs a number, got '{value}'.");
}
