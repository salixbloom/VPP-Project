using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Architecture.Tests;

/// <summary>
/// Guards the AppHost's project paths (<c>PLAN.md</c> 0.6).
/// <para>
/// Aspire 17 replaced <c>AddProject&lt;Projects.X&gt;()</c> with <c>AddDotnetProject(name, path)</c>.
/// The type-based form was checked by the compiler; a path is a string, so a typo now survives the
/// build and only shows up as a failed resource when the AppHost is run - or, worse, in CI minutes
/// into an end-to-end test. These tests restore the compile-time guarantee at the cost of one fast
/// docker-free check.
/// </para>
/// </summary>
[Trait("Category", "Architecture")]
public sealed class AppHostWiringTests
{
    /// <summary>
    /// Walks up from the test assembly to the repository root. Located by marker files rather than
    /// a fixed number of parent hops, so it does not break when the output path changes
    /// (Debug/Release, or a TFM bump adding a directory level).
    /// </summary>
    internal static string RepositoryRoot
    {
        get
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);

            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SpokaneVpp.sln"))
                    && File.Exists(Path.Combine(directory.FullName, "PLAN.md")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new DirectoryNotFoundException(
                $"No repository root above {AppContext.BaseDirectory}.");
        }
    }

    private static string AppHostDirectory => Path.Combine(RepositoryRoot, "src", "AppHost");

    private static string ProgramSource =>
        File.ReadAllText(Path.Combine(AppHostDirectory, "Program.cs"));

    /// <summary>Every <c>.csproj</c> path mentioned in the AppHost's source.</summary>
    private static IReadOnlyList<string> DeclaredProjectPaths =>
        Regex.Matches(ProgramSource, @"""(?<path>[^""]+\.csproj)""")
            .Select(match => match.Groups["path"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public void Every_project_path_in_the_apphost_resolves_to_a_real_project()
    {
        IReadOnlyList<string> paths = DeclaredProjectPaths;

        // Non-vacuity: a regex that matched nothing would make the loop below pass trivially.
        paths.Count.ShouldBe(
            4, $"expected the four services; found: {string.Join(", ", paths)}");

        foreach (string path in paths)
        {
            // Paths in the AppHost are relative to the AppHost project directory, which is how
            // Aspire resolves them at run time.
            string resolved = Path.GetFullPath(Path.Combine(AppHostDirectory, path));

            File.Exists(resolved).ShouldBeTrue(
                $"AppHost references '{path}', which resolves to '{resolved}' - no such file.");
        }
    }

    [Fact]
    public void The_apphost_wires_every_service_named_in_the_plan()
    {
        string source = ProgramSource;

        // The resource names the end-to-end tests and PLAN.md 0.6 refer to. A rename on one side
        // only would otherwise surface as a timeout waiting for a resource that does not exist.
        foreach (string service in new[] { "sim-host", "vpp-ingest", "market-sim", "dashboard" })
        {
            source.ShouldContain(
                $"\"{service}\"",
                Case.Sensitive,
                $"PLAN.md 0.6 names {service} as one of the orchestrated services.");
        }
    }

    /// <summary>
    /// The broker image must match the one the integration test's fixture starts. If they drift,
    /// the integration test stops exercising the broker the system actually runs.
    /// </summary>
    [Fact]
    public void The_broker_image_is_pinned_and_not_latest()
    {
        string source = ProgramSource;

        source.ShouldContain("eclipse-mosquitto");
        source.ShouldNotContain(
            "\"latest\"",
            Case.Sensitive,
            "a floating image tag would make the orchestration non-reproducible");
    }
}
