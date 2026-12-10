using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tests.Shared;

/// <summary>
/// Golden-file helpers: hash state at checkpoints, compare against stored hashes, and compare
/// stored CSV traces (<c>PLAN.md</c> "Shared test infrastructure").
/// <para>
/// Two kinds of comparison, deliberately kept separate because they answer different questions. A
/// <b>hash</b> answers "did anything at all change?" cheaply and is the right check for
/// determinism, where any difference is a failure. A <b>trace</b> answers "what changed, and by how
/// much?" and is the right check for physics, where a small difference is expected and a large one
/// is not. Using a hash for the second would turn every rounding change into an opaque failure;
/// using a trace for the first would let a reordering slip through.
/// </para>
/// <para>
/// Nothing here writes a golden file as a side effect of a failing comparison.
/// <c>AGENTS.md</c> forbids silently updating approved snapshots - a test that regenerates its own
/// expectation always passes and therefore tests nothing. Updating is a deliberate act via
/// <see cref="WriteGolden"/>.
/// </para>
/// </summary>
public static class GoldenFile
{
    /// <summary>Directory under a test project where golden files live.</summary>
    public const string DirectoryName = "GoldenFiles";

    /// <summary>
    /// Hashes a sequence of checkpoint values into a stable hex digest.
    /// <para>
    /// Values are written in a fixed invariant-culture round-trip format ("R") rather than hashed
    /// as raw bytes: the digest is meant to be stable across machines, and a round-trippable
    /// decimal string is reproducible in a way that a reinterpreted float bit pattern is not
    /// guaranteed to be across platforms. It also keeps a failing digest diffable against the
    /// trace file, which raw bytes would not.
    /// </para>
    /// <para>
    /// SHA-256 is used because it is stable across runtimes. <c>string.GetHashCode</c> is
    /// randomised per process and <c>object.GetHashCode</c> is not specified to be stable at all,
    /// so neither can back a stored expectation.
    /// </para>
    /// </summary>
    /// <param name="values">The checkpoint values, in a deterministic order.</param>
    /// <returns>Lowercase hex SHA-256 of the formatted values.</returns>
    public static string HashCheckpoints(IEnumerable<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        StringBuilder builder = new();
        foreach (double value in values)
        {
            // A trailing separator after every value, including the last, so that the sequences
            // [1.0, 2.0] and [1.0, 2.0, 0.0] cannot produce the same input string.
            builder.Append(value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }

        return HashText(builder.ToString());
    }

    /// <summary>Hashes text into a lowercase hex SHA-256 digest, normalising line endings.</summary>
    /// <param name="text">The text to hash.</param>
    public static string HashText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // Normalise CRLF: this repo is developed on Windows and CI runs on Linux, and git may
        // rewrite line endings in the stored file. Without this the same data hashes differently on
        // the two platforms, which would look like non-determinism in the simulation.
        string normalised = text.Replace("\r\n", "\n", StringComparison.Ordinal);

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalised));
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Resolves a golden file's path inside the test project's <see cref="DirectoryName"/> folder.
    /// </summary>
    /// <param name="fileName">File name, including extension.</param>
    /// <returns>An absolute path, which need not exist yet.</returns>
    public static string PathFor(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        return Path.Combine(AppContext.BaseDirectory, DirectoryName, fileName);
    }

    /// <summary>
    /// Reads a stored golden file.
    /// </summary>
    /// <param name="fileName">File name, including extension.</param>
    /// <exception cref="GoldenFileMissingException">
    /// The file does not exist. Thrown rather than returning null so a missing expectation fails
    /// loudly: a test that treats "no golden file" as "nothing to compare" silently passes forever.
    /// </exception>
    public static string ReadGolden(string fileName)
    {
        string path = PathFor(fileName);

        if (!File.Exists(path))
        {
            throw new GoldenFileMissingException(
                $"No golden file at '{path}'. Generate it deliberately with " +
                $"{nameof(GoldenFile)}.{nameof(WriteGolden)} and review the contents before " +
                "committing - never as an automatic side effect of a failing test.");
        }

        return File.ReadAllText(path);
    }

    /// <summary>
    /// Writes or replaces a golden file. Call this from a one-off tool or an explicitly run test,
    /// never from the comparison path.
    /// </summary>
    /// <param name="fileName">File name, including extension.</param>
    /// <param name="content">The content to store.</param>
    public static void WriteGolden(string fileName, string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        string path = PathFor(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// Formats a trace as CSV for storage or comparison.
    /// </summary>
    /// <param name="headers">Column headers.</param>
    /// <param name="rows">
    /// Rows of values, each the same length as <paramref name="headers"/>.
    /// </param>
    /// <exception cref="ArgumentException">A row's length does not match the header count.</exception>
    public static string FormatCsv(
        IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<double>> rows)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);

        StringBuilder builder = new();
        builder.Append(string.Join(',', headers)).Append('\n');

        int rowIndex = 0;
        foreach (IReadOnlyList<double> row in rows)
        {
            if (row.Count != headers.Count)
            {
                throw new ArgumentException(
                    $"Row {rowIndex} has {row.Count} values but there are {headers.Count} headers.",
                    nameof(rows));
            }

            for (int i = 0; i < row.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                // "R" keeps the value round-trippable, so a stored trace can be re-read and
                // compared numerically rather than only as text.
                builder.Append(row[i].ToString("R", CultureInfo.InvariantCulture));
            }

            builder.Append('\n');
            rowIndex++;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Parses a CSV trace produced by <see cref="FormatCsv"/>.
    /// </summary>
    /// <param name="csv">The CSV text.</param>
    /// <returns>The headers and the parsed rows.</returns>
    /// <exception cref="FormatException">A cell is not a round-trippable number.</exception>
    public static (IReadOnlyList<string> Headers, IReadOnlyList<double[]> Rows) ParseCsv(string csv)
    {
        ArgumentNullException.ThrowIfNull(csv);

        string[] lines = csv
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        if (lines.Length == 0)
        {
            return ([], []);
        }

        string[] headers = lines[0].Split(',');
        List<double[]> rows = new(lines.Length - 1);

        for (int line = 1; line < lines.Length; line++)
        {
            string[] cells = lines[line].Split(',');
            double[] values = new double[cells.Length];

            for (int i = 0; i < cells.Length; i++)
            {
                if (!double.TryParse(cells[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                {
                    throw new FormatException(
                        $"Line {line + 1}, column {i + 1}: '{cells[i]}' is not a number.");
                }
            }

            rows.Add(values);
        }

        return (headers, rows);
    }

    /// <summary>
    /// Compares a produced trace against a stored one, column by column, within tolerance.
    /// <para>
    /// Numeric rather than textual comparison: a stored trace that differs only in the last decimal
    /// place is not a regression, and a text diff cannot express that. Each column is compared
    /// separately so the failure names which quantity drifted.
    /// </para>
    /// </summary>
    /// <param name="fileName">Stored golden CSV file name.</param>
    /// <param name="headers">Headers of the produced trace.</param>
    /// <param name="rows">Rows of the produced trace.</param>
    /// <param name="relative">Relative tolerance per value.</param>
    /// <param name="absolute">Absolute tolerance per value.</param>
    /// <exception cref="GoldenFileMissingException">The golden file does not exist.</exception>
    /// <exception cref="ToleranceException">Shape or values differ beyond tolerance.</exception>
    public static void ShouldMatchGoldenTrace(
        string fileName,
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<double>> rows,
        double? relative = null,
        double? absolute = null)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);

        (IReadOnlyList<string> expectedHeaders, IReadOnlyList<double[]> expectedRows) =
            ParseCsv(ReadGolden(fileName));

        if (!expectedHeaders.SequenceEqual(headers, StringComparer.Ordinal))
        {
            throw new ToleranceException(
                $"{fileName}: headers differ. Stored [{string.Join(", ", expectedHeaders)}], " +
                $"produced [{string.Join(", ", headers)}].");
        }

        if (expectedRows.Count != rows.Count)
        {
            throw new ToleranceException(
                $"{fileName}: stored {expectedRows.Count} rows, produced {rows.Count}.");
        }

        for (int column = 0; column < headers.Count; column++)
        {
            double[] expectedColumn = new double[expectedRows.Count];
            double[] actualColumn = new double[rows.Count];

            for (int row = 0; row < expectedRows.Count; row++)
            {
                expectedColumn[row] = expectedRows[row][column];
                actualColumn[row] = rows[row][column];
            }

            Tolerance.ShouldBeClose(
                expectedColumn, actualColumn, $"{fileName} column '{headers[column]}'", relative, absolute);
        }
    }

    /// <summary>
    /// Compares a checkpoint hash against a stored one.
    /// <para>
    /// Used for determinism, where the expectation is byte equality and any difference is a
    /// failure. The message says what to do about it, because a bare hash mismatch gives a reader
    /// nothing to act on.
    /// </para>
    /// </summary>
    /// <param name="fileName">Stored golden hash file name.</param>
    /// <param name="values">The checkpoint values produced by this run.</param>
    /// <exception cref="GoldenFileMissingException">The golden file does not exist.</exception>
    /// <exception cref="ToleranceException">The hashes differ.</exception>
    public static void ShouldMatchGoldenHash(string fileName, IEnumerable<double> values)
    {
        string expected = ReadGolden(fileName).Trim();
        string actual = HashCheckpoints(values);

        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new ToleranceException(
                $"{fileName}: checkpoint hash changed. Stored {expected}, produced {actual}. " +
                "Either the model changed behaviour - in which case decide whether that was " +
                "intended before updating the golden file - or the run is not deterministic, " +
                "which is a bug regardless of what the new value is.");
        }
    }
}

/// <summary>Thrown when a golden file a test depends on is absent.</summary>
public sealed class GoldenFileMissingException : Exception
{
    /// <summary>Creates the exception with a message naming the missing file.</summary>
    public GoldenFileMissingException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public GoldenFileMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception with no message.</summary>
    public GoldenFileMissingException()
    {
    }
}
