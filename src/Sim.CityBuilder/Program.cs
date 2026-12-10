// Sim.CityBuilder: offline tool that builds the city file (PLAN.md 1.1, 1.7).
//
//   dotnet run --project src/Sim.CityBuilder -- --out city.bin --homes 1000 --circuits 4
using System.Globalization;
using Sim.CityBuilder;
using Sim.Core.Cities;

try
{
    CityOptions options = CityOptions.Parse(args);

    if (options.ShowHelp)
    {
        Console.WriteLine(CityOptions.Usage);
        return 0;
    }

    City city = CityGenerator.Generate(options.Parameters);
    CityFile.WriteFile(options.OutputPath, city);

    long bytes = new FileInfo(options.OutputPath).Length;

    Console.WriteLine(string.Format(
        CultureInfo.InvariantCulture,
        "Wrote {0}: {1:N0} homes, {2:N0} transformers, {3:N0} circuits, {4:N0} substations, " +
        "{5:N0} devices, {6:N0} bytes.",
        options.OutputPath,
        city.HomeCount,
        city.TransformerCount,
        city.CircuitCount,
        city.SubstationCount,
        city.DeviceCount,
        bytes));

    return 0;
}
catch (Exception ex) when (ex is ArgumentException or FormatException or IOException)
{
    // Bad input and unwritable paths are expected failures and get a message, not a stack trace.
    // Anything else is left to propagate: a swallowed invariant failure in the tool that produces
    // the engine's input would be far worse than a crash, because every result downstream would be
    // computed from a city nobody knows is wrong.
    Console.Error.WriteLine($"sim-citybuilder: {ex.Message}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(CityOptions.Usage);
    return 1;
}
