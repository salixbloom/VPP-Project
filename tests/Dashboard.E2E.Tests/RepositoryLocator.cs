namespace Dashboard.E2E.Tests;

/// <summary>
/// Walks up from the test assembly to the repository root, the same marker-file approach
/// <c>Architecture.Tests.AppHostWiringTests</c> already uses - located by content, not a fixed
/// number of parent hops, so it survives a Debug/Release or TFM change.
/// </summary>
internal static class RepositoryLocator
{
    internal static string Root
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

            throw new DirectoryNotFoundException($"No repository root above {AppContext.BaseDirectory}.");
        }
    }
}
