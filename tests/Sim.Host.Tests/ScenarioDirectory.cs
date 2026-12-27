namespace Sim.Host.Tests;

/// <summary>Finds the repository's checked-in <c>scenarios</c> directory from the test output directory.</summary>
internal static class ScenarioDirectory
{
    internal static string FullPath
    {
        get
        {
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "SpokaneVpp.sln")))
            {
                root = root.Parent;
            }

            return Path.Combine(root!.FullName, "scenarios");
        }
    }
}
