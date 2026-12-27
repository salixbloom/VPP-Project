using System.Text.Json;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Architecture.Tests;

/// <summary>
/// Guards the list of slow tests that mutation testing leaves out (decision 0098). Stryker ignores a
/// name that matches nothing, so renaming one of these tests would silently bring back the 3-hour job.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class MutationTestSelectionTests
{
    private static string RepositoryRoot
    {
        get
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SpokaneVpp.sln")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName
                ?? throw new DirectoryNotFoundException($"No repository root above {AppContext.BaseDirectory}.");
        }
    }

    [Fact]
    public void Every_test_left_out_of_mutation_testing_exists()
    {
        using JsonDocument config = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepositoryRoot, "stryker-config.json")));
        config.RootElement.GetProperty("stryker-config").TryGetProperty("test-case-filter", out JsonElement filter)
            .ShouldBeTrue("mutation testing must leave out the slow whole-city tests");

        string[] terms = filter.GetString()!.Split('&');
        string tests = string.Join('\n', Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot, "tests"), "*Tests.cs", SearchOption.AllDirectories)
            .Select(File.ReadAllText));

        foreach (string term in terms)
        {
            Match name = Regex.Match(term, @"^FullyQualifiedName!~(?<class>\w+)\.(?<method>\w+)$");
            name.Success.ShouldBeTrue($"'{term}' should be FullyQualifiedName!~Class.Method");
            Regex.IsMatch(tests, $@"\bclass {name.Groups["class"].Value}\b").ShouldBeTrue($"no class for '{term}'");
            Regex.IsMatch(tests, $@"\b{name.Groups["method"].Value}\(").ShouldBeTrue($"no test for '{term}'");
        }
    }
}
