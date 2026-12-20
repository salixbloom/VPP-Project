using System.Globalization;

namespace Vpp.Market;

/// <summary>
/// Loads PLAN-phase2.md 3.1's one normalized price format:
/// <c>product,interval_start_utc,interval_length_seconds,price_usd</c>, one row per priced
/// interval, timestamps as whole-second UTC instants (<c>yyyy-MM-ddTHH:mm:ssZ</c>).
/// <para>
/// This is the only format any C# code in this solution parses. Real-world source formats (the
/// RPM auction spreadsheet, PJM's Data Miner 2 exports) are cleaned into this shape once by
/// <c>data/pjm.py</c> - the same division of labor <c>data/spokane.py</c> already uses for
/// housing and weather data (see <c>Sim.Weather.SpokaneWeather.Load</c>): a real external format
/// is parsed once, outside this solution, and every C# reader after that sees only the one
/// internal shape. See decision 0061.
/// </para>
/// </summary>
public static class NormalizedPriceFile
{
    private const string Header = "product,interval_start_utc,interval_length_seconds,price_usd";

    /// <summary>
    /// Reads every row, requiring each to name <paramref name="expectedProduct"/> - a defence
    /// against loading the wrong file for a given product, not a multi-product merge. Each
    /// normalized file holds exactly one product's series.
    /// </summary>
    public static IReadOnlyList<PriceInterval> Load(string path, PriceProduct expectedProduct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using StreamReader reader = File.OpenText(path);
        if (reader.ReadLine() != Header)
        {
            throw new FormatException($"{Path.GetFileName(path)} has an unexpected header.");
        }

        List<PriceInterval> intervals = [];
        int lineNumber = 1;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            intervals.Add(ParseLine(line, expectedProduct, Path.GetFileName(path), lineNumber));
        }

        return intervals;
    }

    private static PriceInterval ParseLine(
        string line, PriceProduct expectedProduct, string fileName, int lineNumber)
    {
        string[] fields = line.Split(',');
        if (fields.Length != 4
            || !Enum.TryParse(fields[0], ignoreCase: false, out PriceProduct product)
            || product != expectedProduct
            || !DateTimeOffset.TryParseExact(fields[1], "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset start)
            || !long.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long lengthSeconds)
            || lengthSeconds <= 0
            || !decimal.TryParse(fields[3], NumberStyles.Number | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out decimal price))
        {
            throw new FormatException($"{fileName} line {lineNumber}: malformed {expectedProduct} price row.");
        }

        return new PriceInterval(product, start, TimeSpan.FromSeconds(lengthSeconds), price);
    }
}
