using Shouldly;
using Tests.Shared;
using Xunit;

namespace Tests.Shared.Tests;

/// <summary>
/// Tests the golden-file helpers.
/// <para>
/// The property that matters most is the one asserted in
/// <see cref="A_missing_golden_file_throws_rather_than_passing"/>: a golden-file helper that treats
/// a missing expectation as "nothing to compare" produces tests that pass forever while checking
/// nothing. That is the failure mode worth a test of its own.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class GoldenFileTests
{
    [Fact]
    public void Hashing_is_stable_for_the_same_values()
    {
        string first = GoldenFile.HashCheckpoints([1.0, 2.5, -3.25]);
        string second = GoldenFile.HashCheckpoints([1.0, 2.5, -3.25]);

        first.ShouldBe(second);
        first.Length.ShouldBe(64, "SHA-256 as lowercase hex");
    }

    [Fact]
    public void Hashing_distinguishes_different_values()
    {
        GoldenFile.HashCheckpoints([1.0, 2.0])
            .ShouldNotBe(GoldenFile.HashCheckpoints([1.0, 2.000001]));
    }

    /// <summary>
    /// Order must matter. Aggregation order is exactly the kind of thing that changes when the
    /// engine is parallelised, and a hash that ignored order would hide it.
    /// </summary>
    [Fact]
    public void Hashing_is_order_sensitive()
    {
        GoldenFile.HashCheckpoints([1.0, 2.0])
            .ShouldNotBe(GoldenFile.HashCheckpoints([2.0, 1.0]));
    }

    /// <summary>
    /// The separator-after-every-value detail: without a trailing separator, [1.0, 2.0] and
    /// [1.0, 2.0, 0.0] would hash the same if the formatting ever elided a zero, and a dropped
    /// final checkpoint would go unnoticed.
    /// </summary>
    [Fact]
    public void Hashing_distinguishes_a_trailing_value_from_its_absence()
    {
        GoldenFile.HashCheckpoints([1.0, 2.0])
            .ShouldNotBe(GoldenFile.HashCheckpoints([1.0, 2.0, 0.0]));
    }

    /// <summary>
    /// Windows development, Linux CI, and git rewriting line endings in between. Without
    /// normalisation the same data hashes differently on the two platforms, which would present as
    /// non-determinism in the simulation.
    /// </summary>
    [Fact]
    public void Text_hashing_normalises_line_endings()
    {
        GoldenFile.HashText("a\r\nb\r\n").ShouldBe(GoldenFile.HashText("a\nb\n"));
    }

    [Fact]
    public void Csv_round_trips_through_format_and_parse()
    {
        string[] headers = ["sim_time_s", "load_kw"];
        double[][] rows = [[0.0, 1.5], [1.0, -2.25], [2.0, 1e-7]];

        string csv = GoldenFile.FormatCsv(headers, rows);
        (IReadOnlyList<string> parsedHeaders, IReadOnlyList<double[]> parsedRows) =
            GoldenFile.ParseCsv(csv);

        parsedHeaders.ShouldBe(headers);
        parsedRows.Count.ShouldBe(3);

        for (int row = 0; row < rows.Length; row++)
        {
            // Exact equality, not tolerance: "R" formatting is defined to round-trip, so any
            // difference here is a formatting bug rather than acceptable drift.
            parsedRows[row].ShouldBe(rows[row]);
        }
    }

    [Fact]
    public void Formatting_rejects_a_row_that_does_not_match_the_headers()
    {
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => GoldenFile.FormatCsv(["a", "b"], [[1.0]]));

        exception.Message.ShouldContain("Row 0");
    }

    [Fact]
    public void Parsing_rejects_a_non_numeric_cell()
    {
        Should.Throw<FormatException>(() => GoldenFile.ParseCsv("a,b\n1.0,oops\n"));
    }

    [Fact]
    public void Parsing_empty_text_yields_nothing()
    {
        (IReadOnlyList<string> headers, IReadOnlyList<double[]> rows) = GoldenFile.ParseCsv("");

        headers.ShouldBeEmpty();
        rows.ShouldBeEmpty();
    }

    [Fact]
    public void A_missing_golden_file_throws_rather_than_passing()
    {
        string name = $"does-not-exist-{Guid.NewGuid():N}.csv";

        GoldenFileMissingException exception = Should.Throw<GoldenFileMissingException>(
            () => GoldenFile.ReadGolden(name));

        // The message must tell the reader what to do, and must not suggest the test will fix
        // itself: AGENTS.md forbids regenerating approved snapshots as a side effect.
        exception.Message.ShouldContain(name);
        exception.Message.ShouldContain(nameof(GoldenFile.WriteGolden));
    }

    [Fact]
    public void A_written_golden_trace_matches_itself()
    {
        string name = $"trace-{Guid.NewGuid():N}.csv";
        string[] headers = ["sim_time_s", "load_kw"];
        double[][] rows = [[0.0, 1.5], [1.0, 2.5]];

        try
        {
            GoldenFile.WriteGolden(name, GoldenFile.FormatCsv(headers, rows));

            GoldenFile.ShouldMatchGoldenTrace(name, headers, rows);
        }
        finally
        {
            File.Delete(GoldenFile.PathFor(name));
        }
    }

    [Fact]
    public void A_golden_trace_comparison_fails_when_a_column_drifts()
    {
        string name = $"trace-{Guid.NewGuid():N}.csv";
        string[] headers = ["sim_time_s", "load_kw"];
        double[][] stored = [[0.0, 1.5], [1.0, 2.5]];
        double[][] drifted = [[0.0, 1.5], [1.0, 3.5]];

        try
        {
            GoldenFile.WriteGolden(name, GoldenFile.FormatCsv(headers, stored));

            ToleranceException exception = Should.Throw<ToleranceException>(
                () => GoldenFile.ShouldMatchGoldenTrace(name, headers, drifted));

            // Naming the column is the point: "something drifted" is not actionable.
            exception.Message.ShouldContain("load_kw");
        }
        finally
        {
            File.Delete(GoldenFile.PathFor(name));
        }
    }

    [Fact]
    public void A_golden_trace_comparison_fails_when_headers_differ()
    {
        string name = $"trace-{Guid.NewGuid():N}.csv";

        try
        {
            GoldenFile.WriteGolden(name, GoldenFile.FormatCsv(["a", "b"], [[1.0, 2.0]]));

            Should.Throw<ToleranceException>(
                () => GoldenFile.ShouldMatchGoldenTrace(name, ["a", "c"], [[1.0, 2.0]]));
        }
        finally
        {
            File.Delete(GoldenFile.PathFor(name));
        }
    }

    [Fact]
    public void A_golden_hash_comparison_detects_a_changed_checkpoint()
    {
        string name = $"hash-{Guid.NewGuid():N}.txt";
        double[] values = [1.0, 2.0, 3.0];

        try
        {
            GoldenFile.WriteGolden(name, GoldenFile.HashCheckpoints(values));

            GoldenFile.ShouldMatchGoldenHash(name, values);

            ToleranceException exception = Should.Throw<ToleranceException>(
                () => GoldenFile.ShouldMatchGoldenHash(name, [1.0, 2.0, 3.5]));

            // The message must distinguish the two causes, because the right response differs:
            // an intended behaviour change means updating the file, non-determinism is a bug.
            exception.Message.ShouldContain("deterministic");
        }
        finally
        {
            File.Delete(GoldenFile.PathFor(name));
        }
    }
}
